# Gera os pacotes prontos para instalar:
#   dist\client\                 -> savevault.exe + SaveVault.Agent.exe (Windows, não precisa instalar .NET)
#   dist\server-linux-x64\       -> servidor para o notebook (Linux x64)
#   dist\server-linux-arm64\     -> servidor para ARM (Raspberry Pi etc.)
param(
    [string[]] $ServerRuntimes = @('linux-x64', 'linux-arm64')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
Remove-Item -Recurse -Force $dist -ErrorAction SilentlyContinue

$client = Join-Path $dist 'client'
foreach ($project in 'SaveVault.Cli', 'SaveVault.Agent') {
    dotnet publish (Join-Path $root "src\$project") -c Release -r win-x64 --self-contained -o $client -p:DebugType=none
    if ($LASTEXITCODE -ne 0) { throw "falha ao publicar $project" }
}

foreach ($rid in $ServerRuntimes) {
    $out = Join-Path $dist "server-$rid"
    dotnet publish (Join-Path $root 'src\SaveVault.Server') -c Release -r $rid --self-contained -p:PublishSingleFile=true -p:DebugType=none -o $out
    if ($LASTEXITCODE -ne 0) { throw "falha ao publicar servidor $rid" }
    Copy-Item (Join-Path $root 'deploy\*') $out
    # Garante finais de linha Unix no script de instalação.
    $sh = Join-Path $out 'install.sh'
    [IO.File]::WriteAllText($sh, ((Get-Content $sh -Raw) -replace "`r`n", "`n"))
}

Write-Host ""
Write-Host "Pronto:"
Write-Host "  Cliente: $client"
foreach ($rid in $ServerRuntimes) { Write-Host "  Servidor ($rid): $(Join-Path $dist "server-$rid")" }
