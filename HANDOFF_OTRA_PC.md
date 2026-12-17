# Panel Administrativo Unificado — Guía de Transferencia y Continuación (Otra PC)

> **REGLA DE ORO DEL USUARIO (NO ROMPER JAMÁS):**
> **NO borrar ni modificar datos de ninguna base de datos.**
> Cada sistema funciona como un **módulo separado** dentro de la misma ventana (`Panel Administrativo Unificado`), con su **propio origen local aislado (`127.0.0.1:<puerto>`)** y su **propia base de datos 100% independiente e intacta**.

---

## 1. Contexto de la conversación original

- **Conversación de origen:** `c728e5cd-4441-461a-b95d-c85759e54a9c`
- **Nombre elegido por el usuario:** **Panel Administrativo Unificado**
- **Objetivo:** Unificar en una sola aplicación de escritorio para Windows (`.exe` + instalador de un solo archivo, liviano y sin dependencias externas) los 3 sistemas existentes en la PC #1, y luego sumar en la PC #2 el **4to sistema** que el usuario tiene allá, respetando siempre:
  1. Módulos claramente separados en la navegación lateral y en la pantalla de Inicio (Hub).
  2. Bases de datos totalmente separadas (jamás mezclar tablas ni borrar registros).
  3. Cero pérdida de sesiones, configuraciones o respaldos previos.

---

## 2. Los 3 módulos ya integrados (y sus bases de datos separadas)

| # | ID (`modules.json`) | Nombre | Puerto Local Aislado | Base de Datos Propia (Intacta) | Particularidades / Servicios en 2do plano |
|---|---|---|---|---|---|
| 1 | `interpases` | **Interpases Sucursales** | `127.0.0.1:48765` | **Google Drive / Apps Script** (`Registro de Interpases entre Sucursales` + `Buscador de Códigos y Productos.xlsx`) | Proxy a Apps Script (`AKfycbzcAgbdwRhI1IfHnBdag_kE75Lw2oO1XYLbFe_dvYicNv0W-3uRx8NAf3ud2dHXPrqa-A/exec`), caché RAM+disco, catálogo 1.595 productos (`modules/interpases/catalogo.json`), impresión térmica 80mm/A4 + corte ESC/POS, alertas de envíos entrantes, sincronización horaria de catálogo y pestaña flotante lateral fina `22×92 px` (`Ctrl+Alt+I`) con drawer WebView2. Preserva datos locales en `%LOCALAPPDATA%\SistemaInterpases`. |
| 2 | `cuentas-mayoristas` | **Cuentas Mayoristas (IA)** | `127.0.0.1:8765` | **Supabase Proyecto #1** (`gdkaavwxjemjcrwgjnaf`) | Web app en `modules/cuentas-mayoristas/web/`, Auth + RLS equipo compartido + Storage `comprobantes` + Edge Function `parse-ticket` (IA Gemini para tiques y transferencias). Monitor en 2do plano cada 15 min (límite de crédito, mora, cheques próximos a vencer) + respaldo diario automático en `Documents\CuentasMayoristas\Backups`. Preserva sesión en `%LOCALAPPDATA%\CuentasMayoristas\session.json`. |
| 3 | `frigorifico-cuentas` | **Frigorífico Cuentas** | `127.0.0.1:48766` | **Supabase Proyecto #2 (`frigo`)** (`dzccxpwookyemgnekvqd`) | Bundle React/Vite **v1.0.1 parchado** en `modules/frigorifico-cuentas/web/` (con Realtime auto-reconnect, refresco silencioso cada 5s, `Cache-Control: no-store`, paginación completa sin topes de 400/500 registros y `window.desktopInfo` inyectado). Reemplaza el Electron pesado (~90 MB) por WebView2 liviano (~0,8 MB total con los 3 sistemas). |

- **Hub de Inicio (`hub/index.html`):** corre en `127.0.0.1:48760` y muestra tarjetas en vivo de todos los módulos declarados en `modules.json` más botones rápidos.

---

## 3. Arquitectura técnica del proyecto

```text
panel-administrativo-unificado/
├── modules.json                      # Registro dinámico de módulos (¡acá se suma el Módulo 4!)
├── compilar.ps1                      # Compilador 100% portable (usa csc.exe nativo de Windows)
├── HANDOFF_OTRA_PC.md                # Este documento
├── PROMPT_PARA_ANTIGRAVITY_OTRA_PC.txt  # Prompt listo para pegar en Antigravity en PC #2
├── lib/                              # WebView2 DLLs (Core, WinForms, WebView2Loader)
├── assets/app.ico                    # Ícono de la aplicación
├── hub/index.html                    # Pantalla de Inicio del Panel Unificado
├── modules/
│   ├── interpases/                   # Módulo 1 (web/index.html + catalogo.json + apps-script/)
│   ├── cuentas-mayoristas/           # Módulo 2 (web/ + supabase/)
│   └── frigorifico-cuentas/          # Módulo 3 (web/)
├── src/
│   ├── ModuleConfig.cs               # Carga modules.json (soporta static-web, external-url, interpases, mayoristas)
│   ├── StaticModuleServer.cs         # Servidor HTTP local reutilizable (Cache-Control: no-store + SPA fallback)
│   ├── InterpasesService.cs          # Backend completo Módulo 1 (:48765)
│   ├── MayoristasService.cs          # Backend completo Módulo 2 (:8765)
│   ├── HubServer.cs                  # Servidor Hub (:48760) + API /api/suite/*
│   ├── MainForm.cs                   # Ventana única WinForms + Sidebar colapsable + 1 WebView2 vivo por módulo
│   ├── Program.cs                    # Entry point, Mutex único, Tray unificado, AutoStart Windows
│   └── Installer.cs                  # Instalador GUI de un solo archivo (.exe)
└── dist/
    ├── app/                          # Versión portable lista para ejecutar/probar
    └── Instalador-PanelAdministrativoUnificado.exe  # Instalador final para distribuir a todas las PCs
```

### Detalles clave para no romper nada al editar C#:
1. **Compilador C# 5 (`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`):**
   - El proyecto está diseñado para compilar en **cualquier Windows 10/11 sin instalar Node.js, Python ni .NET SDK**.
   - Por eso, todo código C# en `src/` **DEBE usar sintaxis C# 5** (NO usar interpolación `$"..."`, operador `?.`, `nameof()`, ni miembros `=>` fuera de lambdas).
2. **Aislamiento total por puerto:**
   - Cada módulo corre en su propio puerto `127.0.0.1:<puerto>`, por lo que `localStorage`, cookies, tokens de Supabase y caché jamás colisionan entre módulos.
   - `MainForm` mantiene un `WebView2` vivo por módulo (compartiendo el mismo `CoreWebView2Environment`), logrando cambio instantáneo (`<10 ms`), `Ctrl+V` nativo, `window.print()` nativo y WebSockets Realtime siempre conectados.
3. **Respaldo de archivos en `compilar.ps1`:**
   - `compilar.ps1` copia automáticamente `modules\<nombre>\web` de **cualquier carpeta nueva** dentro de `modules\` al instalador! Si el Módulo 4 necesita archivos extra además de `web/` (por ejemplo un JSON o base local), solo hay que agregar una línea en el bloque `# Copiar solo los archivos de ejecución` de `compilar.ps1`.

---

## 4. Cómo debe unir Antigravity el 4to sistema en la otra PC

Cuando el usuario abra esta carpeta en Antigravity en la PC #2 y señale el 4to sistema, seguir estos pasos:

1. **Inspeccionar el 4to sistema sin borrar ni modificar su base de datos.** Identificar:
   - ¿Qué tecnología usa? (Web estática / React / Vite / HTML+JS / Electron / Next.js / Python / C# / etc.)
   - ¿Cuál es su base de datos propia? (Supabase, Firebase, Google Drive, SQLite, MySQL, etc.)
   - ¿Usa IPC local, impresión directa o servidor local propio?

2. **Integrarlo como Módulo 4 según su tipo:**
   - **Caso A — App Web / Electron sin IPC crítico (el más común, igual que Frigorífico):**
     1. Copiar/compilar el frontend web en `modules/<slug-modulo-4>/web/`.
     2. Agregar una entrada en `modules.json` con `"type": "static-web"`, `"port": 48767`, `"webDir": "modules/<slug-modulo-4>/web"`, y su etiqueta de BD propia (`"dbLabel": "BD: ..."`).
     3. Actualizar el subtítulo del instalador en `src/Installer.cs` (opcional, para mostrar los 4 nombres).
   - **Caso B — App con backend local propio (SQLite, MySQL, API local, impresión térmica o alertas):**
     1. Crear `src/<Modulo4>Service.cs` (C# 5 compatible) o lanzar/proxiar el servicio local en el puerto `48767`.
     2. Registrarlo en `StartAllModuleServices()` y `StopAllServices()` dentro de `src/Program.cs` con su `"type"` propio en `modules.json`.
     3. Agregar el nuevo archivo `.cs` al array `$Sources` en `compilar.ps1`.
   - **Caso C — App web alojada en la nube (`https://...`):**
     1. Agregar la entrada en `modules.json` con `"type": "external-url"` y `"url": "https://..."`.

3. **Recompilar todo con un solo comando:**
   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\compilar.ps1
   ```
   Esto genera el nuevo **`dist\Instalador-PanelAdministrativoUnificado.exe`** con los **4 módulos unidos** y sus **4 bases de datos separadas e intactas**, listo para copiar e instalar en todas las PCs de la empresa.

4. **Verificar en vivo antes de entregar:**
   - Probar que responden todos los puertos locales: `48760` (Hub), `48765` (Interpases), `8765` (Mayoristas IA), `48766` (Frigorífico) y `48767` (Módulo 4).
   - Confirmar que ninguna tabla/registro de ninguna de las 4 bases de datos fue borrado ni alterado.
