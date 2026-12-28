#requires -Version 7.2
# SourceDirectory is the LF checkout pinned in tinyasr-sources.json. ModelDirectory
# contains both uncompressed models and ru.lex. Use new folders under artifacts.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceDirectory,
    [Parameter(Mandatory)][string]$ModelDirectory,
    [Parameter(Mandatory)][string]$WorkDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$AdaptedModel,
    [string]$TranslationSource
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifactRoot = Join-Path $projectRoot 'artifacts'
$manifestPath = Join-Path $PSScriptRoot 'tinyasr-sources.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json

function Get-NewArtifactPath([string]$Path) {
    $fullPath = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path, $PWD.ProviderPath))
    if (!$fullPath.StartsWith("$artifactRoot\", [StringComparison]::OrdinalIgnoreCase) -or
        (Test-Path -LiteralPath $fullPath)) {
        throw 'Choose a new directory under the project artifacts folder.'
    }
    for ($parent = [IO.Directory]::GetParent($fullPath); $parent.FullName -ne $projectRoot; $parent = $parent.Parent) {
        if ($parent.Exists -and ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Reparse staging directory refused.'
        }
    }
    return $fullPath
}

function Get-Sha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Assert-PinnedFile([string]$Path, [string]$Sha256, [long]$SizeBytes = 0) {
    $item = Get-Item -LiteralPath $Path
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        ($SizeBytes -and $item.Length -ne $SizeBytes) -or (Get-Sha256 $Path) -ne $Sha256) {
        throw "Invalid TinyASR file: $($item.Name)"
    }
}

$source = (Get-Item -LiteralPath $SourceDirectory).FullName
$modelRoot = (Get-Item -LiteralPath $ModelDirectory).FullName
$work = Get-NewArtifactPath $WorkDirectory
$destination = Get-NewArtifactPath $OutputDirectory
$receiptPath = "$destination.manifest.json"
if ($work -eq $destination -or $work.StartsWith("$destination\", [StringComparison]::OrdinalIgnoreCase) -or
    $destination.StartsWith("$work\", [StringComparison]::OrdinalIgnoreCase) -or
    $work.StartsWith("$source\", [StringComparison]::OrdinalIgnoreCase) -or
    $destination.StartsWith("$source\", [StringComparison]::OrdinalIgnoreCase) -or
    (Test-Path -LiteralPath $receiptPath)) {
    throw 'Choose separate staging paths outside the source checkout and a new receipt path.'
}

$project = Join-Path $projectRoot 'Egoist.Voice.csproj'
[xml]$projectDocument = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'TinyAsr.props') -Raw
$version = [string]$projectDocument.Project.PropertyGroup.Version
$fileVersion = [string]$projectDocument.Project.PropertyGroup.FileVersion
foreach ($model in $manifest.models) {
    if ($model.id -cnotmatch '^[a-z0-9-]+$' -or $model.fileName -cnotmatch '^[a-z0-9_-]+\.(tzf|onnx)$') {
        throw 'Invalid TinyASR model entry.'
    }
    Assert-PinnedFile -Path (Join-Path $modelRoot $model.fileName) -Sha256 $model.sha256 -SizeBytes $model.sizeBytes
}

$speech = $manifest.models | Where-Object id -eq 'tinyasr-en-ru-uk'
$speechPath = Join-Path $modelRoot $speech.fileName
if ($AdaptedModel) {
    # The pinned TZF3 layout has 1024 float32 Russian joiner biases. No other
    # byte (including the header, blank, durations and other languages) may change.
    $item = Get-Item -LiteralPath $AdaptedModel
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $item.Length -ne $speech.sizeBytes) { throw 'Invalid personal model file.' }
    $base = [IO.File]::ReadAllBytes($speechPath)
    $next = [IO.File]::ReadAllBytes($item.FullName)
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($base)) -ne $speech.sha256) {
        throw 'The base model changed.'
    }
    $start = 36445544
    $end = $start + 4096
    $changed = $false
    for ($i = $start; $i -lt $end; $i += 4) {
        $old = [BitConverter]::ToSingle($base, $i)
        $value = [BitConverter]::ToSingle($next, $i)
        if (![float]::IsFinite($value) -or [Math]::Abs($value - $old) -gt 0.500001) {
            throw 'Invalid Russian bias.'
        }
        if ($old -ne $value) { $changed = $true }
    }
    $speech.sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($next)).ToLowerInvariant()
    [Array]::Copy($base, $start, $next, $start, 4096)
    if (!$changed -or ![Collections.StructuralComparisons]::StructuralEqualityComparer.Equals(
        [Security.Cryptography.SHA256]::HashData($base), [Security.Cryptography.SHA256]::HashData($next))) {
        throw 'Expected changes only to Russian output biases.'
    }
    $speechPath = $item.FullName
}

# Only pinned files enter Cargo's working tree. In particular, never import a local
# build.rs, .cargo/config.toml, generated Cargo.lock or target directory.
New-Item -ItemType Directory -Path $work | Out-Null
$crate = Join-Path $work 'tinyasr'
foreach ($entry in $manifest.sha256.PSObject.Properties) {
    if ($entry.Name -cnotmatch '^(Cargo\.toml|LICENSE|src/(lid/)?[a-z_]+\.rs)$') {
        throw 'Invalid TinyASR source entry.'
    }
    $inputFile = Join-Path $source $entry.Name
    $copy = Join-Path $crate $entry.Name
    Assert-PinnedFile $inputFile $entry.Value
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($copy)) | Out-Null
    [IO.File]::Copy($inputFile, $copy)
    Assert-PinnedFile $copy $entry.Value
}

$previewPatch = Join-Path $PSScriptRoot 'tinyasr-preview.patch'
$lfPatch = Join-Path $work 'preview.patch'
$utterancePatch = Join-Path $PSScriptRoot 'tinyasr-utterance.patch'
$qualityPatch = Join-Path $PSScriptRoot 'tinyasr-quality.patch'
$changes = [IO.File]::ReadAllText($previewPatch) + [IO.File]::ReadAllText($utterancePatch) +
    [IO.File]::ReadAllText($qualityPatch)
[IO.File]::WriteAllText($lfPatch, $changes.ReplaceLineEndings([char]10))
& git -C $crate init --quiet
if ($LASTEXITCODE -ne 0) { throw 'Failed to isolate TinyASR patches from the parent repository.' }
& git -C $crate apply --no-index --check $lfPatch
if ($LASTEXITCODE -ne 0) { throw 'TinyASR preview patch does not apply.' }
& git -C $crate apply --no-index $lfPatch
if ($LASTEXITCODE -ne 0) { throw 'TinyASR preview patch failed.' }
if (!(Select-String -LiteralPath (Join-Path $crate 'src/session.rs') -SimpleMatch 'fn light_preview(' -Quiet) -or
    !(Select-String -LiteralPath (Join-Path $crate 'src/file.rs') -SimpleMatch 'let single = self.audio_eof' -Quiet)) {
    throw 'TinyASR preview patch skipped.'
}
$table = Join-Path $modelRoot 'ru.lex'
$tableHash = '2b31a0ffcbb05d6ee943e824f87ce039247585965613cf08b3355acd9691acfe'
Assert-PinnedFile $table $tableHash 5211416
$compiledTable = Join-Path $crate 'src\ru.lex'
[IO.File]::Copy($table, $compiledTable)
Assert-PinnedFile $compiledTable $tableHash 5211416
$prior = Join-Path $crate 'src\ru_words.rs'
[IO.File]::Copy((Join-Path $projectRoot 'tools\TinyLexicon\ru_words.rs'), $prior)
if (!(Select-String -LiteralPath (Join-Path $crate 'src/model.rs') -SimpleMatch 'ru_words::adjustment' -Quiet) -or
    !(Select-String -LiteralPath (Join-Path $crate 'src/session.rs') -SimpleMatch 'retried_empty' -Quiet)) {
    throw 'TinyASR quality patch skipped.'
}
$target = Join-Path $work 'target'
$cargoArguments = @(
    'rustc', '--offline', '--lib', '--release', '--features', 'c-api',
    '--crate-type', 'cdylib', '--target-dir', $target,
    '--', '-C', 'target-feature=+crt-static', '-C', 'target-cpu=x86-64',
    '--remap-path-prefix', "$crate=tinyasr", '--remap-path-prefix', "$env:USERPROFILE=/build"
)
Push-Location -LiteralPath $crate
try {
    & cargo @cargoArguments
    if ($LASTEXITCODE -ne 0) { throw "TinyASR cargo rustc failed ($LASTEXITCODE)." }
} finally {
    Pop-Location
}
$library = Join-Path $target 'release\tinyasr.dll'
$libraryHash = Get-Sha256 $library

New-Item -ItemType Directory -Path $destination | Out-Null
$publishArguments = @(
    'publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:VoiceFlavor=Compact', '-p:TinyAsr=true', "-p:TinyAsrSha256=$libraryHash",
    '-p:OfflineTranslation=true',
    '-p:PublishReadyToRun=true', '-p:NuGetAudit=false', '--artifacts-path', (Join-Path $work 'obj'),
    '--disable-build-servers', '-o', $destination, '--nologo', '--verbosity', 'minimal'
)
if ($AdaptedModel) { $publishArguments += "-p:TinyAsrModelSha256=$($speech.sha256)" }
& dotnet @publishArguments
if ($LASTEXITCODE -ne 0) { throw "TinyASR dotnet publish failed ($LASTEXITCODE)." }
$executable = Join-Path $destination 'Egoist.Voice.exe'
if ([Diagnostics.FileVersionInfo]::GetVersionInfo($executable).FileVersion -ne $fileVersion -or
    !(Test-Path -LiteralPath (Join-Path $destination 'coreclr.dll') -PathType Leaf)) {
    throw 'Expected self-contained TinyASR publish is missing or has the wrong version.'
}
$installedLibrary = Join-Path $destination 'tinyasr.dll'
[IO.File]::Copy($library, $installedLibrary)
Assert-PinnedFile $installedLibrary $libraryHash
foreach ($model in $manifest.models) {
    $folder = Join-Path $destination "Models\Speech\$($model.id)"
    [IO.Directory]::CreateDirectory($folder) | Out-Null
    $file = Join-Path $folder $model.fileName
    $asset = if ($model.id -eq $speech.id) { $speechPath } else { Join-Path $modelRoot $model.fileName }
    [IO.File]::Copy($asset, $file)
    Assert-PinnedFile -Path $file -Sha256 $model.sha256 -SizeBytes $model.sizeBytes
    [ordered]@{ id=$model.id; sizeBytes=$model.sizeBytes; sha256=$model.sha256 } |
        ConvertTo-Json | Set-Content -LiteralPath "$file.verified.json" -Encoding utf8
}

& "$PSScriptRoot\Prepare-OfflineTranslation.ps1" -ModelsRoot (Join-Path $destination 'Models') -TranslationSource $TranslationSource | Out-Null
$licenses = Join-Path $destination 'Models\Licenses'
[IO.Directory]::CreateDirectory($licenses) | Out-Null
[IO.File]::Copy((Join-Path $crate 'LICENSE'), (Join-Path $licenses 'TinyASR-GPL-3.0.txt'))
$silero = Join-Path $licenses 'Silero-VAD-MIT.txt'
[IO.File]::WriteAllText($silero, ($manifest.sileroLicense.lines -join [char]10))
Assert-PinnedFile $silero $manifest.sileroLicense.sha256
[IO.File]::Copy((Join-Path $projectRoot 'tools\TinyLexicon\NOTICE.md'), (Join-Path $licenses 'wordfreq-RU.md'))
foreach ($notice in @('LICENSE', 'THIRD-PARTY-NOTICES.md')) {
    [IO.File]::Copy((Join-Path $projectRoot $notice), (Join-Path $destination $notice))
}
[IO.File]::WriteAllText((Join-Path $destination 'egoist-voice.portable'), 'tinyasr-en-ru-uk-x64')
[IO.File]::WriteAllText((Join-Path $destination 'START-HERE.txt'), @"
Слог $version · TinyASR · Windows x64
Распознавание и перевод с русского на английский работают на процессоре.

Закройте другой экземпляр Слога и запустите Egoist.Voice.exe из папки с правом записи.
Для диктовки удерживайте настроенную кнопку мыши или сочетание клавиш.
Модели уже в папке Models. Распознавание работает без сети.
Настройки и журнал хранятся в Data рядом с программой.
В режиме «Дословно» слова появляются прямо в поддерживаемом поле. Esc отменяет ввод,
пока поле и положение курсора не изменились. В разделе «Распознавание» можно выключить живой ввод.

Библиотека TinyASR и модель en-ru-uk — $($manifest.license).
В Слоге от 28.12.2026 изменена обработка черновиков, длинной речи и выбор русских слов.
Таблица русских слов из wordfreq 3.1.1 распространяется по CC BY-SA 4.0. См. Models\Licenses\wordfreq-RU.md.
$(if ($AdaptedModel) { 'Русский выходной слой адаптирован на личных записях. Не распространяйте эту копию.' })
$($manifest.repository)/tree/$($manifest.revision)
Silero VAD — MIT. $($manifest.sileroLicense.source)
Модель перевода и условия её использования описаны в Models\Translation\opus-mt-ru-en\OPUS-MT-ru-en-NOTICE.txt.
Сборка с TinyASR распространяется по GPL-3.0-or-later. Условия приведены в Models\Licenses.
Исходники и инструкции по сборке доступны на https://github.com/egoist-ai1/Slog/releases/tag/v$version
"@)

$files = @(Get-ChildItem -LiteralPath $destination -File -Recurse -Force | Sort-Object FullName | ForEach-Object {
    [pscustomobject][ordered]@{
        path=[IO.Path]::GetRelativePath($destination, $_.FullName).Replace('\','/')
        bytes=$_.Length
        sha256=Get-Sha256 $_.FullName
    }
})
$total = ($files | Measure-Object bytes -Sum).Sum
$receipt = [ordered]@{
    schemaVersion=1; version=$version; fileVersion=$fileVersion; generatedAt=[DateTime]::UtcNow.ToString('o')
    flavor='TinyASR CPU Portable'; targetCpu='x86-64'; tinyAsrRevision=$manifest.revision
    tinyAsrSha256=$libraryHash; sourceManifestSha256=Get-Sha256 $manifestPath
    nativePatchSha256=Get-Sha256 $lfPatch; personalModel=[bool]$AdaptedModel; speechSha256=$speech.sha256
    vocabularySha256=$tableHash; vocabularySourceSha256=Get-Sha256 $prior
    modelAssetCount=$manifest.models.Count; modelAssetBytes=($manifest.models | Measure-Object sizeBytes -Sum).Sum
    unpackedBytes=$total; fileCount=$files.Count; files=$files
}
$receipt | ConvertTo-Json -Depth 6 | Out-File -LiteralPath $receiptPath -Encoding utf8 -NoClobber
[pscustomobject]@{ Staging=$destination; Receipt=$receiptPath; Files=$files.Count; Bytes=$total } | ConvertTo-Json
