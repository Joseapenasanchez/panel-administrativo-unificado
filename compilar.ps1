# ==============================================================================
# Compilador 100% Portable — Panel Administrativo Unificado
# Funciona en cualquier PC con Windows 10/11 (usa csc.exe nativo de .NET Framework,
# sin necesidad de instalar Node.js, Python ni Visual Studio).
# ==============================================================================
$ErrorActionPreference = "Stop"

$Root = $PSScriptRoot
$SrcDir = Join-Path $Root "src"
$LibDir = Join-Path $Root "lib"
$AssetsDir = Join-Path $Root "assets"
$DistDir = Join-Path $Root "dist"
$StageDir = Join-Path $DistDir "app"

New-Item -ItemType Directory -Force -Path $AssetsDir, $DistDir | Out-Null

# 1. Localizar compilador C# nativo de Windows (.NET Framework 4.x x64)
$Csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $Csc)) {
    throw "No se encontró csc.exe en $Csc"
}

# 2. Asegurar iconos modernos assets\app.ico (Sistema Gestión) y assets\interpases.ico (Sistema Interpases)
$IcoPath = Join-Path $AssetsDir "app.ico"
$IntIcoPath = Join-Path $AssetsDir "interpases.ico"
$IconGen = Join-Path $Root "scripts\generar-iconos.ps1"
if ((-not (Test-Path $IcoPath)) -or (-not (Test-Path $IntIcoPath))) {
    if (Test-Path $IconGen) {
        & $IconGen
    }
}
if (-not (Test-Path $IntIcoPath)) { $IntIcoPath = $IcoPath }

# 3. Preparar carpeta portable dist\app\ (con soporte NTFS hot-move si el EXE está abierto)
$OldRunDir = Join-Path $DistDir "_running_prev"
New-Item -ItemType Directory -Force -Path $StageDir, $OldRunDir | Out-Null
Get-ChildItem $OldRunDir -File -ErrorAction SilentlyContinue | ForEach-Object {
    Remove-Item -Force $_.FullName -ErrorAction SilentlyContinue
}
$ExistingExe = Join-Path $StageDir "PanelAdministrativoUnificado.exe"
if (Test-Path $ExistingExe) {
    try {
        Remove-Item -Force $ExistingExe -ErrorAction Stop
    } catch {
        $stamp = [DateTime]::Now.Ticks
        Move-Item -Path $ExistingExe -Destination (Join-Path $OldRunDir "$stamp-PanelAdministrativoUnificado.exe") -Force
    }
}
foreach ($sub in @("hub", "assets", "modules")) {
    $sp = Join-Path $StageDir $sub
    if (Test-Path $sp) { Remove-Item -Recurse -Force $sp -ErrorAction SilentlyContinue }
}

# 4. Compilar aplicación principal: PanelAdministrativoUnificado.exe
$AppExe = Join-Path $StageDir "PanelAdministrativoUnificado.exe"
$Sources = @(
    (Join-Path $SrcDir "ModuleConfig.cs"),
    (Join-Path $SrcDir "AutoUpdater.cs"),
    (Join-Path $SrcDir "StaticModuleServer.cs"),
    (Join-Path $SrcDir "MayoristasService.cs"),
    (Join-Path $SrcDir "InterpasesService.cs"),
    (Join-Path $SrcDir "cajas\QrCodeEncoder.cs"),
    (Join-Path $SrcDir "cajas\ArcaWsClient.cs"),
    (Join-Path $SrcDir "cajas\ThermalPrinterEngine.cs"),
    (Join-Path $SrcDir "cajas\SharedLocalDatabase.cs"),
    (Join-Path $SrcDir "cajas\UnifiedCloudSync.cs"),
    (Join-Path $SrcDir "cajas\SharedApiHttpServer.cs"),
    (Join-Path $SrcDir "CajasService.cs"),
    (Join-Path $SrcDir "HubServer.cs"),
    (Join-Path $SrcDir "MainForm.cs"),
    (Join-Path $SrcDir "Program.cs")
)

Write-Host "Compilando PanelAdministrativoUnificado.exe..."
& $Csc /nologo /target:winexe /platform:x64 /optimize+ `
    "/win32icon:$IcoPath" `
    "/out:$AppExe" `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /r:System.Security.dll `
    /r:System.Xml.dll `
    /r:System.Net.Http.dll `
    /r:System.Web.Extensions.dll `
    "/r:$LibDir\Microsoft.Web.WebView2.Core.dll" `
    "/r:$LibDir\Microsoft.Web.WebView2.WinForms.dll" `
    $Sources

if ($LASTEXITCODE -ne 0) {
    throw "Error compilando PanelAdministrativoUnificado.exe (exit $LASTEXITCODE)"
}

# 5. Copiar librerías, configuración, hub y módulos al staging dist\app\
foreach ($dll in @("Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.WinForms.dll", "WebView2Loader.dll")) {
    $srcDll = Join-Path $LibDir $dll
    $dstDll = Join-Path $StageDir $dll
    try { Copy-Item $srcDll $dstDll -Force -ErrorAction Stop } catch { if (-not (Test-Path $dstDll)) { throw } }
}
Copy-Item (Join-Path $Root "modules.json") $StageDir -Force
Copy-Item (Join-Path $Root "hub") (Join-Path $StageDir "hub") -Recurse -Force
Copy-Item $AssetsDir (Join-Path $StageDir "assets") -Recurse -Force

# Copiar solo los archivos de ejecución de cada módulo (web + catalogo.json)
$StageModules = Join-Path $StageDir "modules"
New-Item -ItemType Directory -Force -Path $StageModules | Out-Null
Get-ChildItem (Join-Path $Root "modules") -Directory | ForEach-Object {
    $modName = $_.Name
    $srcMod = $_.FullName
    $dstMod = Join-Path $StageModules $modName
    New-Item -ItemType Directory -Force -Path $dstMod | Out-Null
    if (Test-Path (Join-Path $srcMod "web")) {
        Copy-Item (Join-Path $srcMod "web") (Join-Path $dstMod "web") -Recurse -Force
    }
    if (Test-Path (Join-Path $srcMod "catalogo.json")) {
        Copy-Item (Join-Path $srcMod "catalogo.json") (Join-Path $dstMod "catalogo.json") -Force
    }
}

# 6. Empaquetar payload.zip desde un directorio limpio (evita bloqueos de DLLs si la app está abierta)
$ZipStage = Join-Path $DistDir "_zip_stage"
if (Test-Path $ZipStage) { Remove-Item -Recurse -Force $ZipStage }
New-Item -ItemType Directory -Force -Path $ZipStage | Out-Null
Copy-Item $AppExe $ZipStage -Force
Copy-Item "$LibDir\Microsoft.Web.WebView2.Core.dll","$LibDir\Microsoft.Web.WebView2.WinForms.dll","$LibDir\WebView2Loader.dll" $ZipStage -Force
Copy-Item (Join-Path $Root "modules.json") $ZipStage -Force
Copy-Item (Join-Path $Root "hub") (Join-Path $ZipStage "hub") -Recurse -Force
Copy-Item $AssetsDir (Join-Path $ZipStage "assets") -Recurse -Force
Copy-Item $StageModules (Join-Path $ZipStage "modules") -Recurse -Force

$PayloadZip = Join-Path $DistDir "_payload.zip"
if (Test-Path $PayloadZip) { Remove-Item -Force $PayloadZip }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($ZipStage, $PayloadZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item -Recurse -Force $ZipStage

$InstallerExe = Join-Path $DistDir "Instalador-PanelAdministrativoUnificado.exe"
Write-Host "Compilando Instalador-PanelAdministrativoUnificado.exe..."
& $Csc /nologo /target:winexe /platform:x64 /optimize+ `
    "/win32icon:$IcoPath" `
    "/resource:$PayloadZip,payload.zip" `
    "/out:$InstallerExe" `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /r:System.IO.Compression.dll `
    /r:System.IO.Compression.FileSystem.dll `
    (Join-Path $SrcDir "Installer.cs")

if ($LASTEXITCODE -ne 0) {
    throw "Error compilando Instalador-PanelAdministrativoUnificado.exe (exit $LASTEXITCODE)"
}

Remove-Item -Force $PayloadZip

# 7. Compilar paquete exclusivo para Sucursales: Instalador-InterpasesSucursales.exe (solo Enviar y Recibir)
$SucStage = Join-Path $DistDir "app-sucursal"
if (Test-Path $SucStage) { Remove-Item -Recurse -Force $SucStage }
New-Item -ItemType Directory -Force -Path $SucStage | Out-Null

$SucExe = Join-Path $SucStage "InterpasesSucursal.exe"
$SucSources = @(
    (Join-Path $SrcDir "ModuleConfig.cs"),
    (Join-Path $SrcDir "AutoUpdater.cs"),
    (Join-Path $SrcDir "InterpasesService.cs"),
    (Join-Path $Root "src-sucursales\SucursalProgram.cs")
)

Write-Host "Compilando InterpasesSucursal.exe (Sistema Interpases)..."
& $Csc /nologo /target:winexe /platform:x64 /optimize+ `
    "/win32icon:$IntIcoPath" `
    "/out:$SucExe" `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /r:System.Net.Http.dll `
    /r:System.Web.Extensions.dll `
    "/r:$LibDir\Microsoft.Web.WebView2.Core.dll" `
    "/r:$LibDir\Microsoft.Web.WebView2.WinForms.dll" `
    $SucSources

if ($LASTEXITCODE -ne 0) {
    throw "Error compilando InterpasesSucursal.exe (exit $LASTEXITCODE)"
}

Copy-Item "$LibDir\Microsoft.Web.WebView2.Core.dll","$LibDir\Microsoft.Web.WebView2.WinForms.dll","$LibDir\WebView2Loader.dll" $SucStage -Force
Copy-Item $AssetsDir (Join-Path $SucStage "assets") -Recurse -Force
$modCfgObj = Get-Content (Join-Path $Root "modules.json") -Raw | ConvertFrom-Json
$sucCfgJson = (@{ version = $modCfgObj.version; githubRepo = $modCfgObj.githubRepo } | ConvertTo-Json -Compress)
[System.IO.File]::WriteAllText((Join-Path $SucStage "sucursal-config.json"), $sucCfgJson, (New-Object System.Text.UTF8Encoding($false)))
$SucIntDir = Join-Path $SucStage "interpases"
New-Item -ItemType Directory -Force -Path $SucIntDir | Out-Null
Copy-Item (Join-Path $Root "sucursales-interpases\web") (Join-Path $SucIntDir "web") -Recurse -Force
Copy-Item (Join-Path $Root "modules\interpases\catalogo.json") (Join-Path $SucIntDir "catalogo.json") -Force

$SucZip = Join-Path $DistDir "_payload_suc.zip"
if (Test-Path $SucZip) { Remove-Item -Force $SucZip }
[System.IO.Compression.ZipFile]::CreateFromDirectory($SucStage, $SucZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)

$SucInstallerExe = Join-Path $DistDir "Instalador-InterpasesSucursales.exe"
Write-Host "Compilando Instalador-InterpasesSucursales.exe (Sistema Interpases)..."
& $Csc /nologo /target:winexe /platform:x64 /optimize+ `
    "/win32icon:$IntIcoPath" `
    "/resource:$SucZip,payload_sucursal.zip" `
    "/out:$SucInstallerExe" `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /r:System.IO.Compression.dll `
    /r:System.IO.Compression.FileSystem.dll `
    (Join-Path $Root "src-sucursales\SucursalInstaller.cs")

if ($LASTEXITCODE -ne 0) {
    throw "Error compilando Instalador-InterpasesSucursales.exe (exit $LASTEXITCODE)"
}
Remove-Item -Force $SucZip

Write-Host ""
Write-Host "=== COMPILACION EXITOSA ==="
Get-Item $AppExe, $InstallerExe, $SucInstallerExe | Select-Object Name, @{N="SizeKB";E={[Math]::Round($_.Length/1KB, 1)}}, LastWriteTime | Format-Table -AutoSize
