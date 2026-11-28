[CmdletBinding()]
param([string]$OutputDirectory = 'artifacts/release')

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$phase = [IO.Path]::GetFullPath($OutputDirectory, $root)
$portable = Join-Path $phase 'win-x64'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The Windows .NET Framework x64 compiler is required to build the setup executable.'
}

$publishArguments = @('publish',(Join-Path $root 'src/DiskScope'),'-c','Release','-r','win-x64','--self-contained','true',
    '-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:DebugType=None','-o',$portable)
dotnet @publishArguments
if ($LASTEXITCODE -ne 0) { throw 'DiskScope publish failed.' }

$restore = Get-Content -LiteralPath (Join-Path $root 'src/DiskScope/obj/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
$notices = Join-Path $phase 'THIRD-PARTY-NOTICES.txt'
$noticeText = [Text.StringBuilder]::new()
foreach ($packageId in @('microsoft.netcore.app.runtime.win-x64', 'microsoft.windowsdesktop.app.runtime.win-x64')) {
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
$setup = Join-Path $phase 'DiskScope-Setup.exe'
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
