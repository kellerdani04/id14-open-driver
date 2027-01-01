# Builds out\iD14-OpenDriver-Setup-<version>.exe: one self-contained file (no .NET needed on the
# target PC) holding the service, the mixer panel and the driver INF. The driver catalog is not
# shipped: setup signs it on each PC with a key it throws away (see src\ID14.Setup\DriverCatalog.cs).
# -AsioFrom takes the two ASIO DLLs ready-made from a folder (e.g. from the previous release, when
# src\ID14.Asio has not changed), for a PC without the Visual Studio C++ tools.
param([string]$AsioFrom)
$ErrorActionPreference = 'Stop'
if ($AsioFrom) { $AsioFrom = (Resolve-Path $AsioFrom).Path }
Set-Location $PSScriptRoot
$out = Join-Path $PSScriptRoot 'out'
$app = Join-Path $out 'payload'
Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $app | Out-Null

$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:DebugType=none', '-p:GenerateDocumentationFile=false', '-v', 'q', '-nologo')
# service and panel share one folder and one copy of the runtime
dotnet publish src\ID14.Service\ID14.Service.csproj @common -o $app
if ($LASTEXITCODE) { throw 'publishing the service failed' }
dotnet publish src\ID14.Panel\ID14.Panel.csproj @common -o $app
if ($LASTEXITCODE) { throw 'publishing the panel failed' }
New-Item -ItemType Directory -Force (Join-Path $app 'driver') | Out-Null
Copy-Item driver\id14.inf (Join-Path $app 'driver')
Copy-Item LICENSE, README.md $app -ErrorAction SilentlyContinue
# ASIO driver (native, 64-bit and 32-bit hosts)
New-Item -ItemType Directory -Force (Join-Path $app 'asio') | Out-Null
if ($AsioFrom) { Copy-Item (Join-Path $AsioFrom 'iD14Asio64.dll'), (Join-Path $AsioFrom 'iD14Asio32.dll') (Join-Path $app 'asio') }
else {
    & (Join-Path $PSScriptRoot 'src\ID14.Asio\build.ps1') -OutDir (Join-Path $out 'asio-build')
    Copy-Item (Join-Path $out 'asio-build\x64\iD14Asio64.dll'), (Join-Path $out 'asio-build\x86\iD14Asio32.dll') (Join-Path $app 'asio')
    Remove-Item (Join-Path $out 'asio-build') -Recurse -Force
}
Remove-Item (Join-Path $app 'appsettings.Development.json') -ErrorAction SilentlyContinue

Compress-Archive -Path (Join-Path $app '*') -DestinationPath (Join-Path $out 'payload.zip') -CompressionLevel Optimal

dotnet publish src\ID14.Setup\ID14.Setup.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -v q -nologo -o (Join-Path $out 'setup')
if ($LASTEXITCODE) { throw 'publishing setup failed' }

$version = (Select-Xml -Path src\ID14.Setup\ID14.Setup.csproj -XPath '//Version').Node.InnerText
$final = Join-Path $out "iD14-OpenDriver-Setup-$version.exe"
Move-Item (Join-Path $out 'setup\Setup.exe') $final -Force
Remove-Item (Join-Path $out 'setup') -Recurse -Force
"{0}  {1:N1} MB" -f $final, ((Get-Item $final).Length / 1MB)
"SHA256 {0}" -f (Get-FileHash $final -Algorithm SHA256).Hash
