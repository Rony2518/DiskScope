[CmdletBinding()]
param([string]$OutputDirectory, [switch]$FrameworkDependent)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
if (!$OutputDirectory) {
    $OutputDirectory = if ($FrameworkDependent) { 'artifacts/release-lite' } else { 'artifacts/release' }
}
$phase = [IO.Path]::GetFullPath($OutputDirectory, $root)
$portable = Join-Path $phase 'win-x64'
$intermediates = Join-Path $phase '.build'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The Windows .NET Framework x64 compiler is required to build the setup executable.'
}

$selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
$publishArguments = @('publish',(Join-Path $root 'src/DiskScope'),'-c','Release','-r','win-x64','--self-contained',$selfContained,
    '-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:DebugType=None','-o',$portable,
    '--artifacts-path',$intermediates)
dotnet @publishArguments
if ($LASTEXITCODE -ne 0) { throw 'DiskScope publish failed.' }

$notices = Join-Path $phase 'THIRD-PARTY-NOTICES.txt'
$noticeText = [Text.StringBuilder]::new()
$runtimePackages = if (!$FrameworkDependent) {
    @('microsoft.netcore.app.runtime.win-x64', 'microsoft.windowsdesktop.app.runtime.win-x64')
}
if ($FrameworkDependent) {
    [void]$noticeText.AppendLine('DiskScope Lite requires a separately installed Microsoft .NET 10 Desktop Runtime (x64).')
    # Lite still contains the .NET SDK's native app host.
    $dotnetRoot = Split-Path -Parent (Get-Command dotnet -CommandType Application).Source
    foreach ($name in @('LICENSE.txt', 'ThirdPartyNotices.txt')) {
        $path = Join-Path $dotnetRoot $name
        [void]$noticeText.AppendLine($name)
        [void]$noticeText.AppendLine((Get-Content -LiteralPath $path -Raw))
    }
}
if ($runtimePackages) {
    $restore = Get-Content -LiteralPath (Join-Path $intermediates 'obj/DiskScope/project.assets.json') -Raw |
        ConvertFrom-Json -AsHashtable
}
foreach ($packageId in $runtimePackages) {
    # Self-contained framework packs are recorded as download dependencies by the SDK.
    $dependency = $restore.project.frameworks.Values.downloadDependencies |
        Where-Object { $_.name -eq $packageId } | Select-Object -First 1
    if (!$dependency) { throw "Could not locate runtime license metadata for $packageId." }
    if ($dependency.version -notmatch '^\[([^,\]\s]+)(?:,\s*\1)?\]$') {
        throw "Unexpected version range for $packageId."
    }
    $version = $Matches[1]
    $package = $restore.packageFolders.Keys | ForEach-Object { Join-Path $_ "$packageId/$version" } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
    if (!$package) { throw "Could not locate downloaded runtime pack $packageId $version." }
    $files = Get-ChildItem -LiteralPath $package -File | Where-Object { $_.Name -match '^(LICENSE|THIRD-PARTY-NOTICES)(\..+)?$' }
    if (!$files) { throw "No license or notice files were found in $packageId $version." }
    foreach ($file in $files) {
        [void]$noticeText.AppendLine("$packageId $version / $($file.Name)")
        [void]$noticeText.AppendLine((Get-Content -LiteralPath $file.FullName -Raw))
        [void]$noticeText.AppendLine()
    }
}
$noticeText.ToString() | Set-Content -LiteralPath $notices -Encoding utf8

$stage = [IO.Directory]::CreateTempSubdirectory('DiskScope-setup-').FullName
$compressed = Join-Path $stage 'app.gz'
$hash = Join-Path $stage 'app.sha256'
$remover = Join-Path $stage 'remover.exe'
$setup = Join-Path $phase $(if ($FrameworkDependent) { 'DiskScope-Setup-Lite.exe' } else { 'DiskScope-Setup.exe' })
$source = Join-Path $PSScriptRoot 'Setup.cs'
$window = Join-Path $PSScriptRoot 'SetupWindow.cs'
$payload = Join-Path $portable 'DiskScope.exe'

try {
    $inputFile = [IO.File]::OpenRead($payload)
    try {
        $output = [IO.File]::Create($compressed)
        try {
            $gzip = [IO.Compression.GZipStream]::new($output, [IO.Compression.CompressionLevel]::Optimal)
            try { $inputFile.CopyTo($gzip) } finally { $gzip.Dispose() }
        } finally { $output.Dispose() }
    } finally { $inputFile.Dispose() }
    (Get-FileHash -LiteralPath $payload -Algorithm SHA256).Hash | Set-Content -LiteralPath $hash -Encoding ascii

    $flags = @('/nologo','/target:winexe','/platform:x64','/optimize+','/reference:System.Windows.Forms.dll','/reference:System.Drawing.dll',
        '/reference:Microsoft.CSharp.dll',("/win32manifest:" + (Join-Path $PSScriptRoot 'Application.manifest')),
        ("/win32icon:" + (Join-Path $root 'src/DiskScope/Assets/DiskScope.ico')))
    & $compiler @flags '/define:UNINSTALLER' "/out:$remover" $source $window
    if ($LASTEXITCODE -ne 0) { throw 'Uninstaller compilation failed.' }
    $license = Join-Path $root 'LICENSE'
    $resources = @("/resource:$compressed,DiskScope.Payload","/resource:$hash,DiskScope.PayloadHash",
        "/resource:$remover,DiskScope.Remover","/resource:$license,DiskScope.License","/resource:$notices,DiskScope.Notices")
    if ($FrameworkDependent) { $flags += '/define:FRAMEWORK_DEPENDENT' }
    & $compiler @flags "/out:$setup" @resources $source $window
    if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }

    $verification = Start-Process -FilePath $setup -ArgumentList '--verify' -Wait -PassThru -WindowStyle Hidden
    if ($verification.ExitCode -ne 0) { throw 'Installer payload verification failed.' }
    Get-Item -LiteralPath $setup, $payload
} finally {
    foreach ($file in @($compressed, $hash, $remover)) {
        [IO.File]::Delete($file)
    }
    [IO.Directory]::Delete($stage)
}
