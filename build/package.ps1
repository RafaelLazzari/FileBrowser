<#
.SYNOPSIS
    Gera o instalador e os pacotes de atualização do FileBrowser com o Velopack.

.DESCRIPTION
    1. dotnet publish (Release, self-contained) para o runtime escolhido.
    2. vpk pack: cria em artifacts/installer o Setup (FileBrowserApp-win-Setup.exe), o pacote portátil e os arquivos
       que o app instalado consulta para se atualizar (releases.*.json, *.nupkg).

    O id do pacote é "FileBrowserApp": o Velopack instala em %LOCALAPPDATA%\FileBrowserApp e apaga essa pasta ao
    desinstalar. Os dados do usuário (contas, fila, configurações) ficam em %LOCALAPPDATA%\FileBrowser e sobrevivem
    à desinstalação. Não use "FileBrowser" como id: a desinstalação apagaria o banco.

    Para publicar atualizações, envie o conteúdo de artifacts/installer para o mesmo lugar indicado em -UpdateUrl
    (o workflow .github/workflows/release.yml faz isso nas releases do GitHub).

.EXAMPLE
    ./build/package.ps1 -Version 0.2.0 -UpdateUrl https://github.com/minha-org/FileBrowser
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [string] $Runtime = 'win-x64',
    [string] $UpdateUrl = '',
    [string] $OutputDir = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (-not $OutputDir) { $OutputDir = Join-Path $root 'artifacts/installer' }
$publishDir = Join-Path $root "artifacts/publish/$Runtime"
$mainExe = if ($Runtime -like 'win-*') { 'FileBrowser.exe' } else { 'FileBrowser' }

Push-Location $root
try {
    dotnet tool restore
    if ($LASTEXITCODE) { throw 'dotnet tool restore falhou' }

    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    dotnet publish src/FileBrowser.App -c Release -r $Runtime --self-contained `
        -p:Version=$Version -p:FileBrowserUpdateUrl=$UpdateUrl -o $publishDir
    if ($LASTEXITCODE) { throw 'dotnet publish falhou' }

    dotnet vpk pack --packId FileBrowserApp --packVersion $Version --packTitle FileBrowser --packAuthors FileBrowser `
        --packDir $publishDir --mainExe $mainExe --runtime $Runtime --outputDir $OutputDir `
        --icon src/FileBrowser.App/Assets/filebrowser.ico
    if ($LASTEXITCODE) { throw 'vpk pack falhou' }

    Write-Host "Pacotes em $OutputDir"
    Get-ChildItem $OutputDir | Format-Table Name, Length
}
finally {
    Pop-Location
}
