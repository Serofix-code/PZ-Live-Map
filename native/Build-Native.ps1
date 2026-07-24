param(
    [string]$OutputDirectory
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$build = if ($OutputDirectory) {
    [System.IO.Path]::GetFullPath($OutputDirectory)
} else {
    Join-Path $root "build"
}
$obj = Join-Path $PSScriptRoot "obj\release"
$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"

if (-not (Test-Path $vswhere)) {
    throw "Visual Studio Installer (vswhere.exe) was not found."
}

$vsRoot = & $vswhere -latest -products * -property installationPath
if (-not $vsRoot) {
    throw "Visual Studio was not found."
}

$toolset = Get-ChildItem (Join-Path $vsRoot "VC\Tools\MSVC") -Directory |
    Sort-Object { [version]$_.Name } -Descending |
    Where-Object { Test-Path (Join-Path $_.FullName "bin\Hostx64\x64\cl.exe") } |
    Select-Object -First 1
if (-not $toolset) {
    throw "Install the Visual Studio 'Desktop development with C++' workload."
}

$sdkRoot = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10"
$sdk = Get-ChildItem (Join-Path $sdkRoot "Include") -Directory |
    Sort-Object { [version]$_.Name } -Descending |
    Where-Object {
        (Test-Path (Join-Path $_.FullName "um\Windows.h")) -and
        (Test-Path (Join-Path $sdkRoot "Lib\$($_.Name)\um\x64\Kernel32.lib"))
    } |
    Select-Object -First 1
if (-not $sdk) {
    throw "A Windows 10 or Windows 11 SDK with x64 libraries is required."
}

New-Item -ItemType Directory -Force $build, $obj | Out-Null

$cl = Join-Path $toolset.FullName "bin\Hostx64\x64\cl.exe"
$link = Join-Path $toolset.FullName "bin\Hostx64\x64\link.exe"
$includes = @(
    "/I$($toolset.FullName)\include",
    "/I$($sdk.FullName)\ucrt",
    "/I$($sdk.FullName)\shared",
    "/I$($sdk.FullName)\um",
    "/I$($sdk.FullName)\winrt"
)
$libraries = @(
    "/LIBPATH:$($toolset.FullName)\lib\x64",
    "/LIBPATH:$sdkRoot\Lib\$($sdk.Name)\ucrt\x64",
    "/LIBPATH:$sdkRoot\Lib\$($sdk.Name)\um\x64"
)

& $cl /nologo /EHsc /std:c++17 /O2 /MT /LD @includes `
    "/I$PSScriptRoot\third_party\openjdk\include" `
    "/I$PSScriptRoot\third_party\openjdk\include\win32" `
    "$PSScriptRoot\PZLiveMap.Agent\agent.cpp" `
    "/Fo:$obj\agent.obj" /link @libraries `
    "/OUT:$build\PZLiveMap.NativeAgent.dll"
if ($LASTEXITCODE -ne 0) { throw "Native agent compilation failed." }

& $cl /nologo /EHsc /std:c++17 /O2 /MT /D_CRT_SECURE_NO_WARNINGS `
    @includes /c "$PSScriptRoot\PZLiveMap.Loader\loader.cpp" `
    "/Fo:$obj\loader.obj"
if ($LASTEXITCODE -ne 0) { throw "Loader compilation failed." }

& $cl /nologo /O2 /MT /D_CRT_SECURE_NO_WARNINGS `
    @includes /c "$PSScriptRoot\third_party\jattach\jattach.c" `
    "/Fo:$obj\jattach.obj"
if ($LASTEXITCODE -ne 0) { throw "jattach compilation failed." }

& $link /nologo "$obj\loader.obj" "$obj\jattach.obj" @libraries `
    Advapi32.lib "/OUT:$build\PZLiveMap.Loader.exe"
if ($LASTEXITCODE -ne 0) { throw "Native loader link failed." }

Write-Host "Native components built in $build"
