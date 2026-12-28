#requires -Version 7.2
# Prepare a portable Models directory at build time. The app never downloads these files.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ModelsRoot,
    [string]$TranslationSource
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$revision = 'afe8c6c738ec81b6d033fd8f44f9678a639a7c67'
$source = "https://huggingface.co/Xenova/opus-mt-ru-en/resolve/$revision"
$hashes = [ordered]@{
    'tokenizer.json' = '981cd3d9fef6bb4dda8082afda716b65deb6717cb3ef35ac0b57002c09dec2bb'
    'onnx/encoder_model_quantized.onnx' = 'c10df0466540534bb70c4402d539c349b8bfa9968184cad89f51408cf13e7eb7'
    'onnx/decoder_model_merged_quantized.onnx' = '25e7ff97b201bce64ab9c39749761d657b70b8602bcbc1ce01c67f713e90ffdf'
}

$directory = [IO.Path]::GetFullPath($ModelsRoot, $PWD.ProviderPath)
foreach ($part in @('', 'Translation', 'opus-mt-ru-en')) {
    if ($part) { $directory = Join-Path $directory $part }
    $item = [IO.Directory]::CreateDirectory($directory)
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Refusing linked staging directory $directory"
    }
}

$notice = Join-Path $PSScriptRoot '..\licenses\OPUS-MT-ru-en-NOTICE.txt'
$client = [Net.Http.HttpClient]::new()
try {
    $client.MaxResponseContentBufferSize = 64MB
    $client.Timeout = [TimeSpan]::FromMinutes(5)
    foreach ($entry in $hashes.GetEnumerator()) {
        $name = [IO.Path]::GetFileName($entry.Key)
        $path = Join-Path $directory $name
        if (![IO.File]::Exists($path)) {
            if ($TranslationSource) {
                $local = Get-Item -LiteralPath (Join-Path $TranslationSource $name)
                if ($local.PSIsContainer -or ($local.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $local.Length -gt 64MB) {
                    throw "Invalid offline source $name"
                }
                $bytes = [IO.File]::ReadAllBytes($local.FullName)
            } else {
                $bytes = $client.GetByteArrayAsync("$source/$($entry.Key)").GetAwaiter().GetResult()
            }
            if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -ne $entry.Value) {
                throw "Invalid download digest for $name"
            }
            $stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
            try { $stream.Write($bytes, 0, $bytes.Length) }
            finally { $stream.Dispose() }
        }
        if (([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.Value) {
            throw "Invalid staged file $name. Choose a fresh Models directory."
        }
    }
    $destination = Join-Path $directory ([IO.Path]::GetFileName($notice))
    if (![IO.File]::Exists($destination)) { [IO.File]::Copy($notice, $destination) }
    if (([IO.File]::GetAttributes($destination) -band [IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $notice).Hash -ne (Get-FileHash -LiteralPath $destination).Hash) {
        throw 'Unexpected OPUS-MT notice. Choose a fresh Models directory.'
    }
    $files = foreach ($part in $hashes.Keys) {
        Join-Path $directory ([IO.Path]::GetFileName($part))
    }
    Get-FileHash -LiteralPath ($files + $destination) -Algorithm SHA256
}
finally {
    $client.Dispose()
}
