[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$StagingDirectory,
    [switch]$Build,
    [switch]$TinyAsr
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$versionSource = if ($TinyAsr) { 'scripts\TinyAsr.props' } else { 'Egoist.Voice.csproj' }
[xml]$projectXml = Get-Content -LiteralPath (Join-Path $projectRoot $versionSource) -Raw
$version = [string]$projectXml.Project.PropertyGroup.Version
$fileVersion = [string]$projectXml.Project.PropertyGroup.FileVersion
$artifactRoot = Join-Path $projectRoot 'artifacts'
$stage = (Get-Item -LiteralPath $StagingDirectory -Force).FullName
if (!$stage.StartsWith($artifactRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Staging must be inside project artifacts.' }
for ($parent = [IO.DirectoryInfo]::new($stage); $parent.FullName -ne $projectRoot; $parent = $parent.Parent) {
    if (!$parent.Exists -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid staging directory.' }
}
$output = Split-Path -Parent $stage
$manifestPath = Join-Path $output 'portable-stage.manifest.json'
if ((Get-Item -LiteralPath $manifestPath).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse manifest refused.' }
$manifest = Get-Content -LiteralPath $manifestPath -Encoding UTF8 -Raw | ConvertFrom-Json
$payload = @{}
$total = 0L
foreach ($node in Get-ChildItem -LiteralPath $stage -Recurse -Force) {
    if ($node.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse payload refused.' }
    if ($node.PSIsContainer) { continue }
    $payload.Add($node.FullName.Substring($stage.Length + 1).Replace('\','/'), $node)
    $total += $node.Length
}
if (!$payload.Count -or $payload.Count -ne $manifest.fileCount -or $payload.Count -ne $manifest.files.Count -or
    $total -ne $manifest.unpackedBytes) { throw 'Unexpected staging files or unpacked size.' }
if ($TinyAsr) {
    $pins = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'tinyasr-sources.json') -Raw | ConvertFrom-Json
    $speech = $pins.models | Where-Object id -eq 'tinyasr-en-ru-uk'
    if ($manifest.personalModel -isnot [bool] -or $manifest.personalModel -or 'x86-64' -cne $manifest.targetCpu -or
        'TinyASR CPU Portable' -cne $manifest.flavor -or $version -ne $manifest.version -or $fileVersion -ne $manifest.fileVersion -or
        $speech.sha256 -ne $manifest.speechSha256 -or $manifest.tinyAsrSha256 -isnot [string] -or
        $manifest.tinyAsrSha256 -notmatch '^[0-9a-f]{64}$') {
        throw 'Expected a public TinyASR x86-64 portable manifest matching TinyAsr.props.'
    }
    $opus = 'Models/Translation/opus-mt-ru-en'
    if ($payload.Keys -match '^(Egoist\.Translation\..*|translation-client/.*|Data/.*)$') {
        throw 'Unexpected legacy client or profile in TinyASR.'
    }
    foreach ($required in @('Egoist.Voice.exe', 'Egoist.Voice.dll', 'coreclr.dll', 'egoist-voice.portable', 'onnxruntime.dll',
        'LICENSE', 'THIRD-PARTY-NOTICES.md', 'Models/Licenses/TinyASR-GPL-3.0.txt', 'Models/Licenses/Silero-VAD-MIT.txt',
        'Models/Licenses/wordfreq-RU.md', "$opus/OPUS-MT-ru-en-NOTICE.txt")) {
        if (!$payload.ContainsKey($required) -or !$payload[$required].Length) { throw "Required TinyASR file missing: $required" }
    }
    if ($payload['Egoist.Voice.exe'].VersionInfo.FileVersion -ne $fileVersion) { throw 'Wrong TinyASR executable version.' }
    # Match OPUS-MT pins from Prepare-OfflineTranslation.ps1 without invoking its downloader.
    $expectedHashes = @{
        'tinyasr.dll' = $manifest.tinyAsrSha256
        "$opus/tokenizer.json" = '981cd3d9fef6bb4dda8082afda716b65deb6717cb3ef35ac0b57002c09dec2bb'
        "$opus/encoder_model_quantized.onnx" = 'c10df0466540534bb70c4402d539c349b8bfa9968184cad89f51408cf13e7eb7'
        "$opus/decoder_model_merged_quantized.onnx" = '25e7ff97b201bce64ab9c39749761d657b70b8602bcbc1ce01c67f713e90ffdf'
    }
    foreach ($model in $pins.models) {
        $path = "Models/Speech/$($model.id)/$($model.fileName)"
        if (!$payload.ContainsKey($path) -or $payload[$path].Length -ne $model.sizeBytes) { throw "Invalid TinyASR model: $path" }
        $expectedHashes[$path] = $model.sha256
    }
    foreach ($path in $expectedHashes.Keys) {
        if (!$payload.ContainsKey($path)) { throw "Missing offline asset: $path" }
    }
} elseif ($payload.ContainsKey('tinyasr.dll') -or $manifest.PSObject.Properties['tinyAsrSha256'] -or $payload.Keys -match '\.tzf$') {
    throw 'Use -TinyAsr for a public TinyASR build.'
}
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$lines = foreach ($item in $manifest.files) {
    if ($item.path -isnot [string] -or $item.path -match '(^|/)(\.\.?|Data)(/|$)|[":;\\\r\n{}]' -or
        !$payload.ContainsKey($item.path) -or !$seen.Add($item.path)) { throw 'Unsafe or duplicate payload entry.' }
    $file = $payload[$item.path]
    $source = $file.FullName
    if ($TinyAsr) {
        if ($expectedHashes.ContainsKey($item.path)) {
            if ($expectedHashes[$item.path] -ne $item.sha256) { throw "Unexpected TinyASR asset: $($item.path)" }
        } elseif ($item.path -match '\.(tzf|onnx)$' -or
            ($item.path -match '^Models/Speech/' -and !$expectedHashes.ContainsKey(($item.path -replace '\.verified\.json$', '')))) {
            throw "Unrecognized model: $($item.path)"
        }
    }
    if ($file.Length -ne $item.bytes -or (Get-FileHash -LiteralPath $source).Hash -ne $item.sha256) { throw ('Payload hash mismatch: ' + $item.path) }
    $relativeDirectory = [IO.Path]::GetDirectoryName($item.path.Replace('/','\'))
    $destination = '{app}' + $(if ($relativeDirectory) { '\' + $relativeDirectory } else { '' })
    'Source: "' + $source + '"; DestDir: "' + $destination + '"; Flags: ignoreversion'
}
$compiler = Join-Path $env:USERPROFILE '.nuget\packages\dotnet-innosetup\6.2.1\tools\is\ISCC.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw 'Restore the pinned dotnet tool manifest before building.' }
$installer = Join-Path $output ('Slog-Setup-' + $version + '-win-x64.exe')
if (!$Build) {
    [pscustomobject]@{passed=$true;planOnly=$true;files=$payload.Count;unpackedBytes=$total;installer=$installer;compiler=$compiler} | ConvertTo-Json
    exit 0
}
if (Test-Path -LiteralPath $installer) { throw 'Existing installer preserved; choose a new artifact directory.' }
$include = Join-Path $output 'compact-payload.iss'
[IO.File]::WriteAllLines($include, [string[]]$lines, [Text.UTF8Encoding]::new($true))
$issFile = Join-Path $projectRoot 'installer\EgoistVoiceCompact.iss'
$issBytes = [IO.File]::ReadAllBytes($issFile)
if ($issBytes.Length -lt 3 -or $issBytes[0] -ne 0xEF -or $issBytes[1] -ne 0xBB -or $issBytes[2] -ne 0xBF) {
    $issContent = [IO.File]::ReadAllText($issFile, [Text.Encoding]::UTF8)
    [IO.File]::WriteAllText($issFile, $issContent, [Text.UTF8Encoding]::new($true))
}
$compilerArguments = @("/DPayloadInclude=$include", "/DOutputDir=$output", "/DAppVersion=$version", "/DAppFileVersion=$fileVersion")
if ($TinyAsr) { $compilerArguments += "/DTinySpeechSha256=$($speech.sha256)" }
& $compiler @compilerArguments $issFile > (Join-Path $output 'compact-installer-build.log')
if ($LASTEXITCODE -ne 0) { throw 'Inno compilation failed; see compact-installer-build.log.' }
$size = (Get-Item -LiteralPath $installer).Length
if ($size -gt 900000000) { throw 'Installer exceeds 900 MB.' }
$signature = Get-AuthenticodeSignature -LiteralPath $installer
[ordered]@{passed=$true;generatedAt=[DateTime]::UtcNow.ToString('o');installer=$installer;bytes=$size;sha256=(Get-FileHash -LiteralPath $installer).Hash.ToLowerInvariant();
    signature=$signature.Status.ToString();manifestSha256=(Get-FileHash -LiteralPath $manifestPath).Hash.ToLowerInvariant();compilerVersion=(Get-Item -LiteralPath $compiler).VersionInfo.FileVersion;
    installerExecutedOnHost=$false;cleanWindowsVerified=$false} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'compact-installer.json') -Encoding utf8
Get-Content -LiteralPath (Join-Path $output 'compact-installer.json')
