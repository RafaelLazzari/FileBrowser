<#
.SYNOPSIS
    Instala e inicia o Azurite (emulador do Azure Blob) em segundo plano e espera a porta abrir.

.DESCRIPTION
    Usado pelos workflows de CI e de release, no mesmo passo dos testes: no runner Windows, processos iniciados num
    passo não sobrevivem até o seguinte. Depois de rodar, use FILEBROWSER_AZURITE_CONNECTION=UseDevelopmentStorage=true.
    Requer Node.js.
#>
param([int] $Port = 10000)

$ErrorActionPreference = 'Stop'
npm install --global azurite@3.35.0 --no-fund --no-audit
if ($LASTEXITCODE) { throw 'Falha ao instalar o Azurite.' }

$log = Join-Path ([IO.Path]::GetTempPath()) 'azurite.log'
$arguments = "--inMemoryPersistence --skipApiVersionCheck --blobHost 127.0.0.1 --blobPort $Port"
if ($IsWindows) {
    Start-Process -FilePath cmd.exe -WindowStyle Hidden -ArgumentList '/c', "azurite-blob $arguments > `"$log`" 2>&1"
}
else {
    # Chamada direta: o "&" dentro do sh deixa o Azurite em segundo plano e o sh retorna na hora.
    sh -c "nohup azurite-blob $arguments > '$log' 2>&1 &"
}

for ($i = 0; $i -lt 60; $i++) {
    try {
        $client = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
        $client.Dispose()
        Write-Host "Azurite pronto na porta $Port."
        return
    }
    catch {
        Start-Sleep -Seconds 1
    }
}

Get-Content $log -ErrorAction SilentlyContinue
throw 'O Azurite não iniciou.'
