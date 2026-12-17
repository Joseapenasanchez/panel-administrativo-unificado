<#
.SYNOPSIS
  Compila una nueva versión de Panel Administrativo y la publica en GitHub Releases
  para que todas las PCs de la oficina se actualicen automáticamente al abrir.
.EXAMPLE
  powershell -NoProfile -ExecutionPolicy Bypass -File .\publicar-release.ps1 -Version "2.0.1" -Notes "Mejoras en Tesorería"
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [string]$Notes = "Actualización de Panel Administrativo",
    [string]$Repo = "Joseapenasanchez/panel-administrativo-unificado"
)

$ErrorActionPreference = "Stop"
$Root = $PSScriptRoot
Set-Location $Root

$cleanVer = $Version.Trim().TrimStart("v", "V")
$tag = "v$cleanVer"

# 1. Actualizar version en modules.json
$cfgPath = Join-Path $Root "modules.json"
$cfgText = [System.IO.File]::ReadAllText($cfgPath, [System.Text.Encoding]::UTF8)
$cfgText = [System.Text.RegularExpressions.Regex]::Replace($cfgText, '"version"\s*:\s*"[^"]+"', "`"version`": `"$cleanVer`"")
[System.IO.File]::WriteAllText($cfgPath, $cfgText, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Version actualizada en modules.json -> $cleanVer"

# 2. Compilar ejecutable e instalador
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Root "compilar.ps1")
$installer = Join-Path $Root "dist\Instalador-PanelAdministrativoUnificado.exe"
if (-not (Test-Path $installer)) { throw "No se encontró $installer" }

# 3. Obtener token de GitHub desde Git Credential Manager
$cred = "protocol=https`nhost=github.com`n`n" | git credential fill 2>$null
$passLine = ($cred -split "`n") | Where-Object { $_ -like "password=*" } | Select-Object -First 1
if (-not $passLine) { throw "No se encontró sesión de GitHub en Git Credential Manager. Ejecute 'git push' una vez para autenticarse." }
$token = $passLine.Substring(9).Trim()

$headers = @{
    Authorization = "token $token"
    "User-Agent"  = "PanelAdminReleasePublisher"
    Accept        = "application/vnd.github+json"
}

# 4. Commit y push de código
git add -A
git commit -m "Release $tag - $Notes" 2>$null
git push origin master

# 5. Crear Release en GitHub
$relBody = @{
    tag_name = $tag
    name     = "Panel Administrativo $tag"
    body     = $Notes
    draft    = $false
    prerelease = $false
} | ConvertTo-Json -Compress

Write-Host "Creando GitHub Release $tag en $Repo..."
$rel = Invoke-RestMethod -Method Post -Uri "https://api.github.com/repos/$Repo/releases" -Headers $headers -ContentType "application/json; charset=utf-8" -Body ([System.Text.Encoding]::UTF8.GetBytes($relBody))

# 6. Subir Instalador-PanelAdministrativoUnificado.exe como asset del Release
$uploadUrl = ($rel.upload_url -replace '\{\?name,label\}$', '') + "?name=Instalador-PanelAdministrativoUnificado.exe"
Write-Host "Subiendo Instalador-PanelAdministrativoUnificado.exe..."
$fileBytes = [System.IO.File]::ReadAllBytes($installer)
$asset = Invoke-RestMethod -Method Post -Uri $uploadUrl -Headers $headers -ContentType "application/octet-stream" -Body $fileBytes

$sucInstaller = Join-Path $Root "dist\Instalador-InterpasesSucursales.exe"
if (Test-Path $sucInstaller) {
    $sucUrl = ($rel.upload_url -replace '\{\?name,label\}$', '') + "?name=Instalador-InterpasesSucursales.exe"
    Write-Host "Subiendo Instalador-InterpasesSucursales.exe..."
    $sucBytes = [System.IO.File]::ReadAllBytes($sucInstaller)
    Invoke-RestMethod -Method Post -Uri $sucUrl -Headers $headers -ContentType "application/octet-stream" -Body $sucBytes | Out-Null
}

Write-Host ""
Write-Host "=== RELEASE $tag PUBLICADO CON EXITO ==="
Write-Host "URL: $($rel.html_url)"
Write-Host "Descarga directa: $($asset.browser_download_url)"
Write-Host "Todas las PCs con el Panel Administrativo detectarán automáticamente $tag al abrir."
