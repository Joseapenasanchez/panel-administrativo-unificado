import "jsr:@supabase/functions-js/edge-runtime.d.ts";
import { createClient } from "jsr:@supabase/supabase-js@2";

const corsHeaders = {
  "Access-Control-Allow-Origin": "*",
  "Access-Control-Allow-Headers": "authorization, x-client-info, apikey, content-type",
  "Access-Control-Allow-Methods": "POST, OPTIONS",
};

interface ParsedItem {
  producto: string;
  cantidad: number;
  unidad: string;
  precio_unitario: number;
  subtotal: number;
}

const TICKET_PROMPT = `Eres un experto contable en lectura de tiques, facturas, presupuestos y remitos mayoristas de Argentina y Latinoamérica (impresos, térmicos o manuscritos).
Analizá la imagen enviada y devolvé ÚNICAMENTE un objeto JSON válido con la siguiente estructura exacta:
{
  "fecha": "YYYY-MM-DD o null si no se ve",
  "numero_comprobante": "número de tique/remito/factura o null",
  "cliente_sugerido": "nombre del cliente si figura en el tique o null",
  "total": 0.00,
  "observaciones": "breve nota si algo estaba borroso o si hubo descuentos/recargos, o null",
  "items": [
    {
      "producto": "Nombre claro y limpio del producto",
      "cantidad": 1,
      "unidad": "u | kg | caja | bulto | pack | l | doc",
      "precio_unitario": 0.00,
      "subtotal": 0.00
    }
  ]
}

REGLAS CRÍTICAS:
1. Formato numérico: en Argentina/LatAm los miles suelen llevar punto y los decimales coma (ej: "$ 12.500,50" significa 12500.50; "$ 45.000" significa 45000). Convertí SIEMPRE todos los montos a número decimal estándar JSON (punto decimal, sin separador de miles, sin símbolo $).
2. Si un renglón solo tiene subtotal y cantidad, calculá precio_unitario = subtotal / cantidad. Si solo tiene cantidad y precio_unitario, calculá subtotal = cantidad * precio_unitario.
3. Si el total general figura en el tique, usalo en "total"; si no figura o es ilegible, sumá los subtotales de los items.
4. Normalizá nombres de productos quitando códigos internos irrelevantes pero manteniendo marca/variedad/tamaño útil (ej: "Aceite Girasol 1.5L", "Harina 000 x25kg").
5. Si no se distinguen ítems individuales (solo un total), devolvé items: [] y completá total y observaciones explicándolo.
6. Respondé SOLO JSON puro, sin markdown ni texto adicional.`;

const TRANSFER_PROMPT = `Eres un experto contable en lectura de comprobantes de transferencias bancarias y billeteras virtuales de Argentina y Latinoamérica (Mercado Pago, Banco Nación, Galicia, Santander, BBVA, Macro, Provincia, ICBC, Brubank, Naranja X, Ualá, Modo, Home Banking, PDFs o capturas de pantalla).
Analizá la imagen o PDF del comprobante y devolvé ÚNICAMENTE un objeto JSON válido con esta estructura exacta:
{
  "fecha": "YYYY-MM-DD o null si no se ve",
  "monto": 0.00,
  "numero_comprobante": "código COELSA, N° de operación, N° de comprobante o ID de transferencia (o null)",
  "banco": "Banco o billetera de origen (ej: Mercado Pago, Banco Galicia, Banco Macro) o null",
  "referencia_pago": "Resumen breve con titular/emisor, CUIT y/o alias/CBU destino (ej: De Juan Perez CUIT 20-12345678-9 -> Alias CARNES.MIGNANI)",
  "cliente_sugerido": "Nombre o razón social de quien ENVÍA el dinero (ordenante/origen) o null",
  "observaciones": "Concepto, motivo o nota breve si figura (o null)"
}

REGLAS CRÍTICAS:
1. Formato numérico argentino/LatAm: "$ 1.250.500,00" significa 1250500.00; "$ 85.000" significa 85000. Convertí SIEMPRE "monto" a número decimal estándar JSON (punto decimal, sin separador de miles, sin símbolo $).
2. Si hay múltiples códigos (ej. Código de identificación / COELSA y N° de operación), priorizá el código COELSA o N° de operación principal en "numero_comprobante".
3. En "cliente_sugerido" poné el nombre o razón social del REMITENTE / ORDENANTE (quien realiza el pago), NO el destinatario.
4. Si la fecha está en formato DD/MM/YYYY o "15 de diciembre de 2026", convertila estrictamente a "YYYY-MM-DD".
5. Respondé SOLO JSON puro, sin markdown ni texto adicional.`;

async function callGeminiRaw(
  apiKey: string,
  base64Data: string,
  mimeType: string,
  model: string,
  prompt: string,
): Promise<{ ok: boolean; status: number; parsed?: Record<string, unknown>; error?: string }> {
  const url = `https://generativelanguage.googleapis.com/v1beta/models/${model}:generateContent?key=${encodeURIComponent(apiKey)}`;

  const payload = {
    contents: [
      {
        role: "user",
        parts: [
          { text: prompt },
          {
            inline_data: {
              mime_type: mimeType,
              data: base64Data,
            },
          },
        ],
      },
    ],
    generationConfig: {
      temperature: 0.1,
      responseMimeType: "application/json",
    },
  };

  const resp = await fetch(url, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload),
  });

  if (!resp.ok) {
    const errText = await resp.text();
    return { ok: false, status: resp.status, error: errText };
  }

  const json = await resp.json();
  const rawText = json?.candidates?.[0]?.content?.parts?.[0]?.text;
  if (!rawText) {
    return { ok: false, status: 502, error: "Gemini no devolvió contenido legible." };
  }

  const cleaned = rawText
    .replace(/^```json\s*/i, "")
    .replace(/^```\s*/i, "")
    .replace(/```\s*$/i, "")
    .trim();

  const parsed = JSON.parse(cleaned);
  return { ok: true, status: 200, parsed };
}

function normalizeTicketOutput(parsed: Record<string, unknown>) {
  const items: ParsedItem[] = Array.isArray(parsed.items)
    ? parsed.items
        .map((it: Record<string, unknown>) => {
          const cantidad = Math.max(0.001, Number(it.cantidad) || 1);
          let precioUnitario = Math.max(0, Number(it.precio_unitario) || 0);
          let subtotal = Math.max(0, Number(it.subtotal) || 0);
          if (subtotal === 0 && precioUnitario > 0) {
            subtotal = Number((cantidad * precioUnitario).toFixed(2));
          } else if (precioUnitario === 0 && subtotal > 0) {
            precioUnitario = Number((subtotal / cantidad).toFixed(2));
          }
          return {
            producto: String(it.producto || "Producto sin nombre").trim(),
            cantidad: Number(cantidad.toFixed(3)),
            unidad: String(it.unidad || "u").trim().slice(0, 12),
            precio_unitario: Number(precioUnitario.toFixed(2)),
            subtotal: Number(subtotal.toFixed(2)),
          };
        })
        .filter((it: ParsedItem) => it.producto.length > 0)
    : [];

  const sumItems = Number(items.reduce((acc, it) => acc + it.subtotal, 0).toFixed(2));
  const total = Number(parsed.total) > 0 ? Number(Number(parsed.total).toFixed(2)) : sumItems;

  return {
    fecha: typeof parsed.fecha === "string" && /^\d{4}-\d{2}-\d{2}$/.test(parsed.fecha)
      ? parsed.fecha
      : null,
    numero_comprobante: parsed.numero_comprobante ? String(parsed.numero_comprobante).trim() : null,
    cliente_sugerido: parsed.cliente_sugerido ? String(parsed.cliente_sugerido).trim() : null,
    total,
    observaciones: parsed.observaciones ? String(parsed.observaciones).trim() : null,
    items,
  };
}

function normalizeTransferOutput(parsed: Record<string, unknown>) {
  const montoNum = Number(parsed.monto);
  return {
    fecha: typeof parsed.fecha === "string" && /^\d{4}-\d{2}-\d{2}$/.test(parsed.fecha)
      ? parsed.fecha
      : null,
    monto: Number.isFinite(montoNum) && montoNum > 0 ? Number(montoNum.toFixed(2)) : 0,
    numero_comprobante: parsed.numero_comprobante ? String(parsed.numero_comprobante).trim() : null,
    banco: parsed.banco ? String(parsed.banco).trim() : null,
    referencia_pago: parsed.referencia_pago ? String(parsed.referencia_pago).trim() : null,
    cliente_sugerido: parsed.cliente_sugerido ? String(parsed.cliente_sugerido).trim() : null,
    observaciones: parsed.observaciones ? String(parsed.observaciones).trim() : null,
  };
}

Deno.serve(async (req: Request) => {
  if (req.method === "OPTIONS") {
    return new Response("ok", { headers: corsHeaders });
  }

  try {
    const authHeader = req.headers.get("Authorization");
    if (!authHeader) {
      return new Response(JSON.stringify({ error: "Falta encabezado de autorización." }), {
        status: 401,
        headers: { ...corsHeaders, "Content-Type": "application/json" },
      });
    }

    const supabaseUrl = Deno.env.get("SUPABASE_URL") ?? "";
    const supabaseAnonKey = Deno.env.get("SUPABASE_ANON_KEY") ?? "";
    const supabase = createClient(supabaseUrl, supabaseAnonKey, {
      global: { headers: { Authorization: authHeader } },
    });

    const { data: userData, error: authErr } = await supabase.auth.getUser();
    if (authErr || !userData?.user) {
      return new Response(JSON.stringify({ error: "Sesión inválida o expirada." }), {
        status: 401,
        headers: { ...corsHeaders, "Content-Type": "application/json" },
      });
    }

    const body = await req.json();
    const mode: string = body?.mode === "transfer" ? "transfer" : "ticket";
    const imageBase64: string = body?.imageBase64 || "";
    const mimeType: string = body?.mimeType || "image/jpeg";
    const apiKey = Deno.env.get("GEMINI_API_KEY") || body?.geminiApiKey || "";

    if (!apiKey) {
      return new Response(
        JSON.stringify({
          error:
            "Falta configurar la API Key de Google Gemini. Agregala en Configuración o como secreto GEMINI_API_KEY en Supabase.",
          code: "MISSING_GEMINI_KEY",
        }),
        { status: 400, headers: { ...corsHeaders, "Content-Type": "application/json" } },
      );
    }

    if (!imageBase64) {
      return new Response(JSON.stringify({ error: "No se recibió el archivo del comprobante." }), {
        status: 400,
        headers: { ...corsHeaders, "Content-Type": "application/json" },
      });
    }

    const cleanBase64 = imageBase64.includes(",") ? imageBase64.split(",")[1] : imageBase64;
    const prompt = mode === "transfer" ? TRANSFER_PROMPT : TICKET_PROMPT;
    const models = ["gemini-3-flash-preview", "gemini-3.1-flash-lite", "gemini-flash-lite-latest", "gemini-flash-latest"];
    let lastError = "No se pudo procesar la imagen con Gemini.";

    for (const model of models) {
      const result = await callGeminiRaw(apiKey, cleanBase64, mimeType, model, prompt);
      if (result.ok && result.parsed) {
        const normalized = mode === "transfer"
          ? normalizeTransferOutput(result.parsed)
          : normalizeTicketOutput(result.parsed);
        return new Response(
          JSON.stringify({ ...normalized, model_used: model, mode }),
          { status: 200, headers: { ...corsHeaders, "Content-Type": "application/json" } },
        );
      }
      lastError = result.error || lastError;
      if (result.status === 400 || result.status === 401 || result.status === 403) {
        break;
      }
    }

    return new Response(
      JSON.stringify({ error: `Error al leer el comprobante con Gemini: ${lastError}` }),
      { status: 502, headers: { ...corsHeaders, "Content-Type": "application/json" } },
    );
  } catch (err) {
    return new Response(
      JSON.stringify({ error: `Error interno: ${err instanceof Error ? err.message : String(err)}` }),
      { status: 500, headers: { ...corsHeaders, "Content-Type": "application/json" } },
    );
  }
});
