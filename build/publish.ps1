param(
    [ValidateSet('win-x64','osx-arm64','osx-x64','linux-x64')]
    [string]$Rid = 'win-x64',
    [bool]$ReadyToRun = ($Rid -eq 'win-x64'),
    [switch]$Installer
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/..").Path
$version = ([xml](Get-Content -Raw "$root/Directory.Build.props")).Project.PropertyGroup.Version
$output = Join-Path $root "artifacts/publish/$Rid"
$stage = Join-Path $root "artifacts/staging/$Rid"
foreach ($path in @($output, $stage)) {
    if (Test-Path -LiteralPath $path) {
        $resolved = (Resolve-Path -LiteralPath $path).Path
        if ($resolved -ne [IO.Path]::GetFullPath($path) -or
            (Get-Item -LiteralPath $resolved).LinkType) { throw 'Unexpected publish directory' }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
New-Item -ItemType Directory -Path $output -Force | Out-Null
# Desktop carries the newest shared Microsoft.Extensions and System assemblies.
# Keep these versions when the three self-contained payloads overlap.
foreach ($project in 'ModelSetup','Cli','Desktop') {
    $source = "$root/src/SmartFileSearch.$project/SmartFileSearch.$project.csproj"
    dotnet publish $source -c Release -r $Rid --self-contained true -o "$stage/$project" "-p:PublishReadyToRun=$ReadyToRun" -p:DebugType=None
    if ($LASTEXITCODE) { throw "Publish failed for $project" }
    Get-ChildItem "$stage/$project" | Where-Object Name -ne runtimes | Copy-Item -Destination $output -Recurse -Force
    if (Test-Path "$stage/$project/runtimes/$Rid") {
        New-Item -ItemType Directory -Force "$output/runtimes" | Out-Null
        Copy-Item "$stage/$project/runtimes/$Rid" "$output/runtimes/" -Recurse -Force
    }
}
Get-ChildItem -LiteralPath $output -Recurse -File -Filter '*.pdb' | Remove-Item -Force
foreach ($manifest in Get-ChildItem -LiteralPath $output -Filter '*.deps.json') {
    $deps = Get-Content -Raw -LiteralPath $manifest.FullName | ConvertFrom-Json -AsHashtable
    foreach ($library in $deps.targets[$deps.runtimeTarget.name].Values) {
        if (!$library.runtime) { continue }
        foreach ($asset in $library.runtime.GetEnumerator()) {
            $file = Join-Path $output ([IO.Path]::GetFileName($asset.Key))
            $actual = [Reflection.AssemblyName]::GetAssemblyName($file).Version
            $required = $asset.Value.assemblyVersion
            if ($required -and $actual -lt [version]$required) {
                throw "$file ($actual) is older than $required required by $($manifest.Name)"
            }
            $required = $asset.Value.fileVersion
            if ($required -and [Diagnostics.FileVersionInfo]::GetVersionInfo($file).FileVersionRaw -lt [version]$required) {
                throw "$file has a file version older than $required required by $($manifest.Name)"
            }
        }
    }
}
Copy-Item "$root/NOTICE","$root/THIRD-PARTY-NOTICES.md","$root/licenses" $output -Recurse
if ($Rid -eq 'win-x64') {
    foreach ($file in 'pdfium.dll','runtimes/win-x64/native/vulkan/ggml-vulkan.dll',
        'runtimes/win-x64/native/noavx/llama.dll','SmartFileSearch.Desktop.exe','sfs.exe','SmartFileSearch.ModelSetup.exe') {
        if (!(Test-Path "$output/$file")) { throw "Missing $file" }
    }
    if (Get-ChildItem $output -Recurse -File -Include *.so,*.dylib,*.gguf,*.pdb) { throw 'Unexpected payload' }
}
if ($Installer) {
    if ($Rid -ne 'win-x64') { throw 'Inno Setup requires win-x64' }
    $compiler = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "$([Environment]::GetFolderPath('ProgramFilesX86'))\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (!$compiler) { throw 'Install with winget install JRSoftware.InnoSetup' }
    & $compiler /Q "/DAppVersion=$version" "$PSScriptRoot/installer/SmartFileSearch.iss"
    if ($LASTEXITCODE) { throw 'ISCC failed' }
}
if ($Rid -ne 'win-x64') {
    tar -czf "$root/artifacts/SmartFileSearch-$version-$Rid.tar.gz" -C $output .
    if ($LASTEXITCODE) { throw 'Archive failed' }
}
