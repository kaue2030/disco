#requires -Version 5.1
<#
.SYNOPSIS
    Gera o pacote portátil self-contained (win-x64 single-file) do TeleDisco
    com rclone.exe oficial verificado via SHA256SUMS e arquivo ZIP pronto para distribuição.
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$ProjectPath = Join-Path $ScriptDir "src\TeleDisco.App\TeleDisco.App.csproj"
$DistDir = Join-Path $ScriptDir "dist"
$OutputDir = Join-Path $DistDir "TeleDisco-Portatil"
$BinDir = Join-Path $OutputDir "bin"
$RcloneDest = Join-Path $BinDir "rclone.exe"
$ZipOutputPath = Join-Path $DistDir "TeleDisco-Portatil.zip"

Write-Host "==> 1/5 Publicando TeleDisco.exe (win-x64 self-contained single-file)..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
New-Item -ItemType Directory -Force -Path $BinDir | Out-Null

& dotnet publish $ProjectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $OutputDir

if ($LASTEXITCODE -ne 0) {
    throw "Falha no dotnet publish (código $LASTEXITCODE)."
}

# Remove quaisquer .pdb residuais
Get-ChildItem -Path $OutputDir -Filter "*.pdb" -ErrorAction SilentlyContinue | Remove-Item -Force

Write-Host "==> 2/5 Criando marcador portable.mode..." -ForegroundColor Cyan
Set-Content -Path (Join-Path $OutputDir "portable.mode") -Value "TeleDisco Portable Mode" -Encoding UTF8

Write-Host "==> 3/5 Verificando/baixando rclone.exe oficial (com validação SHA256SUMS)..." -ForegroundColor Cyan
if (Test-Path $RcloneDest) {
    Write-Host "    rclone.exe já presente em $RcloneDest (reaproveitado)." -ForegroundColor Green
}
else {
    $versionRaw = (Invoke-RestMethod -Uri "https://downloads.rclone.org/version.txt").Trim()
    $version = ($versionRaw -split '\s+')[-1]
    if (-not $version.StartsWith("v")) {
        $version = "v$version"
    }
    if ($version -notmatch '^v\d+\.\d+(\.\d+)?(-[A-Za-z0-9.]+)?$') {
        throw "Formato de versão do rclone inválido: $version"
    }

    $zipName = "rclone-$version-windows-amd64.zip"
    $baseUrl = "https://downloads.rclone.org/$version"
    $shaSumsText = Invoke-RestMethod -Uri "$baseUrl/SHA256SUMS"

    $expectedHash = $null
    foreach ($line in ($shaSumsText -split "`n")) {
        $trimmed = $line.Trim()
        if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
        $parts = $trimmed -split '\s+'
        if ($parts.Length -ge 2) {
            $filePart = $parts[1].TrimStart('*')
            if ($filePart -ieq $zipName) {
                $expectedHash = $parts[0].Trim().ToLowerInvariant()
                break
            }
        }
    }

    if ([string]::IsNullOrWhiteSpace($expectedHash)) {
        throw "Hash SHA-256 para '$zipName' não encontrado em SHA256SUMS oficial."
    }

    $tempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("teledisco_rclone_" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Force -Path $tempDir | Out-Null
    $tempZip = Join-Path $tempDir $zipName
    try {
        Write-Host "    Baixando $zipName..."
        Invoke-WebRequest -Uri "$baseUrl/$zipName" -OutFile $tempZip -UseBasicParsing

        $actualHash = (Get-FileHash -Path $tempZip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $expectedHash) {
            throw "FALHA SHA-256! Esperado: $expectedHash | Obtido: $actualHash"
        }
        Write-Host "    SHA-256 verificado com sucesso ($actualHash)." -ForegroundColor Green

        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [System.IO.Compression.ZipFile]::OpenRead($tempZip)
        try {
            $entry = $archive.Entries | Where-Object {
                ($_.FullName -notlike "*..*") -and ([System.IO.Path]::GetFileName($_.FullName) -ieq "rclone.exe")
            } | Select-Object -First 1

            if ($null -eq $entry) {
                throw "rclone.exe não encontrado dentro do pacote oficial."
            }

            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $RcloneDest, $true)
        }
        finally {
            $archive.Dispose()
        }
    }
    finally {
        if (Test-Path $tempDir) {
            Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue
        }
    }
}

Write-Host "==> 4/5 Gerando LEIA-ME.txt..." -ForegroundColor Cyan
$readmeContent = @"
============================================================
  TeleDisco — Versão Portátil (Windows 10/11 64-bit)
============================================================

Não precisa instalar o .NET nem configurar o rclone: tudo já
está incluído nesta pasta!

COMO USAR EM 3 PASSOS:

1. Execute TeleDisco.exe.
   - Se este computador ainda não tiver o driver WinFsp, abra
     a seção "Opções" dentro do app e clique em "Instalar WinFsp"
     (ou baixe em https://winfsp.dev).

2. Na tela de login inicial:
   - Informe seu API ID e API Hash gratuitos de https://my.telegram.org
     e clique em "Salvar".
   - Conecte-se escaneando o QR Code no app do Telegram no celular
     (ou use Telefone + Código + 2FA).

3. Pronto!
   - A unidade virtual T:\ com capacidade virtual de 1 PB (1 Petabyte)
     será montada automaticamente no Explorador de Arquivos do Windows.
   - Seus arquivos são salvos no canal privado "Armazenamento" da sua conta.
   - Excluir um arquivo no Explorer envia apenas para a Lixeira Segura
     do app, sem apagar as mensagens originais no Telegram.

MODO PORTÁTIL:
- Como esta pasta contém o arquivo 'portable.mode', suas configurações,
  índice e logs são salvos dentro de .\dados\ (credenciais e sessão
  sempre cifradas com Windows DPAPI do usuário atual).
"@
Set-Content -Path (Join-Path $OutputDir "LEIA-ME.txt") -Value $readmeContent -Encoding UTF8

Write-Host "==> 5/5 Gerando pacote ZIP portátil (excluindo quaisquer dados pessoais)..." -ForegroundColor Cyan
if (Test-Path $ZipOutputPath) {
    Remove-Item -Force $ZipOutputPath
}

$FilesToZip = @(
    (Join-Path $OutputDir "TeleDisco.exe"),
    (Join-Path $OutputDir "portable.mode"),
    (Join-Path $OutputDir "LEIA-ME.txt"),
    (Join-Path $OutputDir "bin")
)
Compress-Archive -Path $FilesToZip -DestinationPath $ZipOutputPath -CompressionLevel Optimal -Force

$exeSizeMB = [Math]::Round(((Get-Item (Join-Path $OutputDir "TeleDisco.exe")).Length / 1MB), 2)
$rcloneSizeMB = [Math]::Round(((Get-Item $RcloneDest).Length / 1MB), 2)
$zipSizeMB = [Math]::Round(((Get-Item $ZipOutputPath).Length / 1MB), 2)

Write-Host ""
Write-Host "Pacote portátil gerado com sucesso!" -ForegroundColor Green
Write-Host "  Executável : $OutputDir\TeleDisco.exe ($exeSizeMB MB)"
Write-Host "  rclone     : $RcloneDest ($rcloneSizeMB MB)"
Write-Host "  ZIP pronto : $ZipOutputPath ($zipSizeMB MB)"
