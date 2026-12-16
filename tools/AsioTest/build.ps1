# Builds tools\AsioTest\asiotest64.exe and asiotest32.exe with the Visual Studio C++ tools.
$ErrorActionPreference = 'Stop'
$vs = Get-ChildItem "$env:ProgramFiles\Microsoft Visual Studio\*\*\VC\Auxiliary\Build\vcvarsall.bat", "${env:ProgramFiles(x86)}\Microsoft Visual Studio\*\*\VC\Auxiliary\Build\vcvarsall.bat" -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | Select-Object -First 1
if (-not $vs) { throw 'Visual Studio C++ build tools not found' }
$bin = Join-Path $PSScriptRoot 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null
foreach ($a in 'x64', 'x86') {
    $n = if ($a -eq 'x64') { 'asiotest64.exe' } else { 'asiotest32.exe' }
    cmd /c "`"$($vs.FullName)`" $a >nul && cl /nologo /O2 /MT /EHsc /W4 /std:c++17 /DUNICODE /D_UNICODE `"$PSScriptRoot\asiotest.cpp`" /Fo`"$bin\\`" /Fe`"$bin\$n`""
    if ($LASTEXITCODE) { throw "building asiotest ($a) failed" }
}
Remove-Item "$bin\*.obj"
