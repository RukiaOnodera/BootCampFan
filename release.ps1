# Builds the files for a GitHub release into dist\: the installer and a portable zip.
# Needs the .NET 10 SDK and Inno Setup 6.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$work = Join-Path $env:TEMP 'BootCampFan-release'   # short path: some tools stop at 260 characters
$app = "$work\BootCampFan"
$dist = "$root\dist"
$version = ([xml](Get-Content "$root\src\BootCampFan.csproj")).Project.PropertyGroup.Version | Where-Object { $_ }

$iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 was not found.' }

if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Force $app, $dist | Out-Null

# No debug files, and no local paths inside the binaries.
& "$env:ProgramFiles\dotnet\dotnet.exe" publish "$root\src\BootCampFan.csproj" -c Release -o $app --nologo -v minimal `
    "-p:BaseIntermediateOutputPath=$work\obj/" "-p:BaseOutputPath=$work\bin/" `
    -p:DebugType=none -p:DebugSymbols=false "-p:PathMap=$root\src=/src%2C$work=/build"
if ($LASTEXITCODE) { throw 'Build failed.' }

# A Windows App SDK helper this app never uses. It only crashes when someone opens it by mistake.
Remove-Item "$app\RestartAgent.exe"

$packages = Join-Path $env:USERPROFILE '.nuget\packages'
$licenses = "$app\licenses"
New-Item -ItemType Directory $licenses | Out-Null
Copy-Item "$root\LICENSE" "$app\LICENSE.txt"
Copy-Item "$root\third_party\PawnIO.Modules" "$licenses\PawnIO.Modules" -Recurse
Copy-Item "$packages\microsoft.windowsappsdk.winui\2.7.2\license.txt" "$licenses\WindowsAppSDK-LICENSE.txt"
Copy-Item "$packages\microsoft.windowsappsdk.winui\2.7.2\NOTICE.txt" "$licenses\WindowsAppSDK-WinUI-NOTICE.txt"
Copy-Item "$packages\microsoft.windowsappsdk.base\2.7.2\NOTICE.txt" "$licenses\WindowsAppSDK-NOTICE.txt"
Copy-Item "$packages\microsoft.web.webview2\*\LICENSE.txt" "$licenses\WebView2-LICENSE.txt"
Copy-Item "$packages\microsoft.web.webview2\*\NOTICE.txt" "$licenses\WebView2-NOTICE.txt"
Copy-Item "$env:ProgramFiles\dotnet\LICENSE.txt" "$licenses\dotnet-LICENSE.txt"
Copy-Item "$env:ProgramFiles\dotnet\ThirdPartyNotices.txt" "$licenses\dotnet-ThirdPartyNotices.txt"

$zip = "$dist\BootCampFan-$version-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
foreach ($file in Get-ChildItem $app -Recurse -File) {
    $name = $file.FullName.Substring($work.Length + 1).Replace('\', '/')
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $name, 'Optimal')
}
$archive.Dispose()

& $iscc /Qp "/DVersion=$version" "/DSource=$app" "/DOutput=$dist" "$root\installer\BootCampFan.iss"
if ($LASTEXITCODE) { throw 'Installer build failed.' }

Get-ChildItem "$dist\BootCampFan-$version-*" | ForEach-Object {
    '{0}  {1:N1} MB  {2}' -f $_.Name, ($_.Length / 1MB), (Get-FileHash $_.FullName).Hash.ToLower()
}
