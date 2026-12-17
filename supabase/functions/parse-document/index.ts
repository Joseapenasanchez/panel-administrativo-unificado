import "jsr:@supabase/functions-js/edge-runtime.d.ts";
import { createClient } from "jsr:@supabase/supabase-js@2";
import { GoogleGenAI } from "npm:@google/genai@^3.8.0";

const corsHeaders = {
  "Access-Control-Allow-Origin": "*",
  "Access-Control-Allow-Headers": "authorization, x-client-info, apikey, content-type",
  "Access-Control-Allow-Methods": "POST, OPTIONS",
};

const CHECK_PROMPT = `Analizá la imagen de este cheque (físico o ECHEQ de Argentina/Latinoamérica) y extraé con máxima precisión sus datos en JSON puro con esta estructura exacta:
{
  "numero_cheque": "número de cheque de 8 dígitos o serie/número visible (string o null)",
  "banco": "nombre limpio del banco emisor, ej: Banco Galicia, Banco Nación, Santander, BBVA, Macro, Provincia, Credicoop (string o null)",
  "monto": 0.00,
  "fecha_emision": "YYYY-MM-DD o null",
  "fecha_cobro": "YYYY-MM-DD (fecha de pago/vencimiento en cheques diferidos; si es cheque común al día, usar la misma fecha_emision) o null",
  "titular": "nombre o razón social del librador/firmante titular de la cuenta emisora (string o null)",
  "cuit_librador": "CUIT del librador con guiones XX-XXXXXXXX-X o solo números (string o null)",
  "tipo_cheque": "comun | diferido | echeq",
  "observaciones": "nota breve si algo es dudoso o si tiene endoso/cruzado, o null"
}
Reglas críticas:
1. En montos argentinos "$ 1.250.000,50" es 1250000.50 (punto decimal, sin separador de miles). Verificá coherencia entre el importe en números y el importe escrito en letras.
2. En cheques de pago diferido argentinos aparecen dos fechas: la primera ("de emisión") va en fecha_emision y la segunda ("páguese el..." / fecha de pago) va en fecha_cobro. Convertí toda fecha (ej. "16 de Diciembre de 2026" o "16/12/2026") a YYYY-MM-DD.
3. Devolvé ÚNICAMENTE JSON válido sin bloques markdown.`;

const INVOICE_PROMPT = `Analizá la imagen de esta factura, remito o ticket de proveedor (Argentina/LatAm) y devolvé ÚNICAMENTE JSON válido con esta estructura:
{
  "proveedor_sugerido": "nombre o razón social del proveedor emisor o null",
  "cuit_proveedor": "CUIT del proveedor o null",
  "tipo_comprobante": "Factura A | Factura B | Factura C | Remito | Ticket | Nota de Crédito",
  "numero_comprobante": "punto de venta y número ej 0001-00012345 o null",
  "fecha": "YYYY-MM-DD o null",
  "fecha_vencimiento": "YYYY-MM-DD o null",
  "rubro_sugerido": "Mercadería | Insumos y Descartables | Servicios | Alquiler | Mantenimiento | Combustible y Logística | Limpieza | Otros",
  "detalle": "resumen claro de los conceptos comprados",
  "monto_total": 0.00
}
Convertí todos los importes a decimal estándar JSON (punto decimal, sin separador de miles) y las fechas a YYYY-MM-DD.`;

Deno.serve(async (req: Request) => {
  if (req.method === "OPTIONS") {
    return new Response("ok", { headers: corsHeaders });
  }

  try {
    const body = await req.json();
    const mode = body?.mode === "invoice" ? "invoice" : "check";
    const imageBase64: string = body?.imageBase64 || "";
    const mimeType: string = body?.mimeType || "image/jpeg";

    if (!imageBase64) {
      return new Response(JSON.stringify({ error: "No se recibió la imagen." }), {
        status: 400,
        headers: { ...corsHeaders, "Content-Type": "application/json" },
      });
    }

    let apiKey: string = Deno.env.get("GEMINI_API_KEY") || body?.geminiApiKey || "";
    if (!apiKey) {
      try {
        const sbUrl = Deno.env.get("SUPABASE_URL") ?? "";
        const sbKey = Deno.env.get("SUPABASE_SERVICE_ROLE_KEY") ?? Deno.env.get("SUPABASE_ANON_KEY") ?? "";
        if (sbUrl && sbKey) {
          const sb = createClient(sbUrl, sbKey);
          const { data } = await sb.from("sistema_config").select("valor").eq("clave", "gemini_api_key").maybeSingle();
          if (data?.valor) apiKey = String(data.valor).trim();
        }
      } catch {}
    }

    if (!apiKey) {
      return new Response(
        JSON.stringify({
          error: "Falta configurar la clave de lectura de imágenes (Gemini API Key). Podés cargarla una sola vez en Usuarios y Auditoría -> Configuración.",
          code: "MISSING_GEMINI_KEY",
        }),
        { status: 400, headers: { ...corsHeaders, "Content-Type": "application/json" } },
      );
    }

    const cleanBase64 = imageBase64.includes(",") ? imageBase64.split(",")[1] : imageBase64;
    const prompt = mode === "invoice" ? INVOICE_PROMPT : CHECK_PROMPT;
    const ai = new GoogleGenAI({ apiKey });

    const models = ["gemini-4-hydrogen", "gemini-3.5-flash-lite", "gemini-3.1-flash-lite"];
    let lastErr = "No se pudo interpretar la imagen.";

    for (const model of models) {
      try {
        const interaction = await ai.interactions.create({
          model,
          store: false,
          input: [
            { type: "text", text: prompt },
            { type: "image", data: cleanBase64, mime_type: mimeType },
          ],
          response_format: {
            type: "text",
            mime_type: "application/json",
          },
        });

        const raw = (interaction.output_text || "").trim()
          .replace(/^```json\s*/i, "")
          .replace(/^```\s*/i, "")
          .replace(/```\s*$/i, "")
          .trim();

        if (!raw) continue;
        const parsed = JSON.parse(raw);
        return new Response(JSON.stringify({ ok: true, mode, model, data: parsed }), {
          status: 200,
          headers: { ...corsHeaders, "Content-Type": "application/json" },
        });
      } catch (e) {
        lastErr = e instanceof Error ? e.message : String(e);
      }
    }

    return new Response(JSON.stringify({ error: "No se pudo leer el documento: " + lastErr }), {
      status: 502,
      headers: { ...corsHeaders, "Content-Type": "application/json" },
    });
  } catch (err) {
    return new Response(
      JSON.stringify({ error: err instanceof Error ? err.message : String(err) }),
      { status: 500, headers: { ...corsHeaders, "Content-Type": "application/json" } },
    );
  }
});
