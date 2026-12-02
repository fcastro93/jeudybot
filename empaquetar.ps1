<#
.SYNOPSIS
  Compila Acta y arma el paquete que se sube a GitHub Releases.

.DESCRIPTION
  Deja en dist\ la carpeta Acta\ (Acta.exe, acta-cli.exe y todo lo necesario, sin instalar .NET)
  y el archivo Acta-v<version>-win-x64.zip con su suma SHA-256.
  Requisito unico: el SDK de .NET indicado en global.json.

.EXAMPLE
  .\empaquetar.ps1
  .\empaquetar.ps1 -Version 0.2.0
  .\empaquetar.ps1 -SinPruebas
#>
param(
    [string]$Version,
    [switch]$SinPruebas
)

$ErrorActionPreference = 'Stop'
$raiz = $PSScriptRoot
Set-Location $raiz

if (-not $Version) {
    $props = [xml](Get-Content (Join-Path $raiz 'Directory.Build.props'))
    $Version = ($props.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
}
$Version = $Version.TrimStart('v')
if ($Version -notmatch '^\d+\.\d+\.\d+') { throw "Version no valida: '$Version' (se espera algo como 0.1.0)" }

function Invoke-Paso([string]$titulo, [scriptblock]$accion) {
    Write-Host ""
    Write-Host "== $titulo ==" -ForegroundColor Cyan
    & $accion
    if ($LASTEXITCODE -ne 0) { throw "Fallo el paso: $titulo (codigo $LASTEXITCODE)" }
}

$dist = Join-Path $raiz 'dist'
$carpeta = Join-Path $dist 'Acta'
$zip = Join-Path $dist "Acta-v$Version-win-x64.zip"
if (Test-Path $carpeta) { Remove-Item $carpeta -Recurse -Force }
if (Test-Path $zip) { Remove-Item $zip -Force }
New-Item -ItemType Directory -Force $carpeta | Out-Null

if (-not $SinPruebas) {
    Invoke-Paso 'Pruebas unitarias' {
        dotnet test --project tests\Acta.Tests\Acta.Tests.csproj -c Release --filter-trait 'Categoria=Unidad'
    }
}

# Los dos ejecutables se publican en la misma carpeta: comparten el runtime de .NET incluido.
$comunes = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', "-p:Version=$Version",
             '-p:DebugType=none', '-p:DebugSymbols=false', '-p:PublishReadyToRun=false', '-o', $carpeta, '--nologo')
Invoke-Paso 'Publicar Acta.exe' { dotnet publish src\Acta.App\Acta.App.csproj @comunes }
Invoke-Paso 'Publicar acta-cli.exe' { dotnet publish src\Acta.Cli\Acta.Cli.csproj @comunes }

foreach ($exe in 'Acta.exe', 'acta-cli.exe') {
    if (-not (Test-Path (Join-Path $carpeta $exe))) { throw "No se genero $exe" }
}

# Instrucciones para quien abre el .exe por primera vez y datos ficticios para el modo de demostracion.
Copy-Item (Join-Path $raiz 'README.md') (Join-Path $carpeta 'LEEME.txt')
$ejemplos = Join-Path $carpeta 'ejemplos'
New-Item -ItemType Directory -Force $ejemplos | Out-Null
Copy-Item (Join-Path $raiz 'ejemplos\proyecto-ficticio') $ejemplos -Recurse
Copy-Item (Join-Path $raiz 'ejemplos\reunion-ficticia') $ejemplos -Recurse

Invoke-Paso 'Comprobar acta-cli.exe' {
    $ayuda = & (Join-Path $carpeta 'acta-cli.exe') ayuda
    $ayuda | Select-Object -First 1
}

Write-Host ""
Write-Host "== Comprimir ==" -ForegroundColor Cyan
# Las entradas se escriben una a una con '/' como separador: Compress-Archive y ZipFile.CreateFromDirectory
# usan la barra invertida en Windows PowerShell 5.1, y algunos programas no extraen bien esos archivos.
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$base = (Split-Path $carpeta -Parent).TrimEnd('\') + '\'
$stream = [System.IO.File]::Open($zip, [System.IO.FileMode]::Create)
$archive = New-Object System.IO.Compression.ZipArchive($stream, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($archivo in (Get-ChildItem $carpeta -Recurse -File | Sort-Object FullName)) {
        $nombre = $archivo.FullName.Substring($base.Length).Replace('\', '/')
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $archivo.FullName, $nombre, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally {
    $archive.Dispose()
    $stream.Dispose()
}
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
"$hash  $(Split-Path $zip -Leaf)" | Set-Content -Encoding ascii "$zip.sha256"

$mb = [math]::Round((Get-Item $zip).Length / 1MB, 1)
$archivos = (Get-ChildItem $carpeta -Recurse -File).Count
Write-Host ""
Write-Host "Listo: $zip ($mb MB, $archivos archivos)" -ForegroundColor Green
Write-Host "SHA-256: $hash"
