# Builds the ASIO driver for 64-bit and 32-bit hosts with the Visual Studio C++ tools:
#   out\asio\x64\iD14Asio64.dll   out\asio\x86\iD14Asio32.dll
param([string]$OutDir = (Join-Path $PSScriptRoot '..\..\out\asio'))
$ErrorActionPreference = 'Stop'
$vs = Get-ChildItem "$env:ProgramFiles\Microsoft Visual Studio\*\*\VC\Auxiliary\Build\vcvarsall.bat", "${env:ProgramFiles(x86)}\Microsoft Visual Studio\*\*\VC\Auxiliary\Build\vcvarsall.bat" -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1 | ForEach-Object { $_.Directory.Parent.Parent.Parent.FullName }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvarsall.bat'
if (-not (Test-Path $vcvars)) { throw 'Visual Studio C++ build tools not found' }
foreach ($arch in @(@{ a = 'x64'; n = 'iD14Asio64.dll' }, @{ a = 'x86'; n = 'iD14Asio32.dll' })) {
    $dir = Join-Path $OutDir $arch.a
    $obj = Join-Path $dir 'obj'
    New-Item -ItemType Directory -Force $obj | Out-Null
    $cmd = "`"$vcvars`" $($arch.a) >nul && cl /nologo /O2 /MT /EHsc /W4 /WX /std:c++17 /DUNICODE /D_UNICODE /LD " +
           "`"$PSScriptRoot\id14asio.cpp`" /Fo`"$obj\\`" /Fe`"$dir\$($arch.n)`" /link /DEF:`"$PSScriptRoot\id14asio.def`" /NOLOGO"
    cmd /c $cmd
    if ($LASTEXITCODE) { throw "building the $($arch.a) ASIO driver failed" }
    Remove-Item $obj -Recurse -Force
    Get-ChildItem $dir -Include *.exp, *.lib -Recurse | Remove-Item
}
