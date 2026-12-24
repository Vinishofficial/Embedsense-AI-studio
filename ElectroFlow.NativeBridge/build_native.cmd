@echo off
setlocal enabledelayedexpansion

set "CONFIG=%~1"
if "%CONFIG%"=="" set "CONFIG=Debug"
set "PROJ_DIR=%~2"
if "%PROJ_DIR%"=="" set "PROJ_DIR=%~dp0"
if "%PROJ_DIR:~-1%"=="\" set "PROJ_DIR=%PROJ_DIR:~0,-1%"
set "OUT_DIR=%~3"
if "%OUT_DIR%"=="" set "OUT_DIR=%PROJ_DIR%\bin\%CONFIG%\x64"
set "OBJ_DIR=%PROJ_DIR%\obj\%CONFIG%\x64"

if not exist "%OUT_DIR%" mkdir "%OUT_DIR%"
if not exist "%OBJ_DIR%" mkdir "%OBJ_DIR%"

where cl.exe >nul 2>&1
if errorlevel 1 (
    set "VCVARS="
    for %%E in (Insiders Community Professional Enterprise Preview BuildTools) do (
        if exist "C:\Program Files\Microsoft Visual Studio\18\%%E\VC\Auxiliary\Build\vcvars64.bat" (
            set "VCVARS=C:\Program Files\Microsoft Visual Studio\18\%%E\VC\Auxiliary\Build\vcvars64.bat"
            goto :found_vs
        )
        if exist "C:\Program Files\Microsoft Visual Studio\2022\%%E\VC\Auxiliary\Build\vcvars64.bat" (
            set "VCVARS=C:\Program Files\Microsoft Visual Studio\2022\%%E\VC\Auxiliary\Build\vcvars64.bat"
            goto :found_vs
        )
    )
    if exist "%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" (
        for /f "usebackq delims=" %%I in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -prerelease -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do (
            if exist "%%I\VC\Auxiliary\Build\vcvars64.bat" set "VCVARS=%%I\VC\Auxiliary\Build\vcvars64.bat"
        )
    )
:found_vs
    if "!VCVARS!"=="" (
        echo ERROR: Could not locate Visual Studio vcvars64.bat for MSVC C++20 compilation.
        exit /b 1
    )
    call "!VCVARS!" >nul
)

set "SDK_UM_LIB="
if defined WindowsSdkDir if defined WindowsSDKVersion (
    set "CAND=%WindowsSdkDir%Lib\%WindowsSDKVersion%um\x64"
    if exist "!CAND!" set "SDK_UM_LIB=!CAND!"
)
if "!SDK_UM_LIB!"=="" (
    for /f "delims=" %%D in ('dir /b /ad /o-n "C:\Program Files (x86)\Windows Kits\10\Lib\10.*" 2^>nul') do (
        if exist "C:\Program Files (x86)\Windows Kits\10\Lib\%%D\um\x64" (
            set "SDK_UM_LIB=C:\Program Files (x86)\Windows Kits\10\Lib\%%D\um\x64"
            goto :found_sdk_lib
        )
    )
)
:found_sdk_lib

set "SDK_UM_INC="
for /f "delims=" %%D in ('dir /b /ad /o-n "C:\Program Files (x86)\Windows Kits\10\Include\10.*" 2^>nul') do (
    if exist "C:\Program Files (x86)\Windows Kits\10\Include\%%D\um" (
        set "SDK_UM_INC=C:\Program Files (x86)\Windows Kits\10\Include\%%D\um"
        set "SDK_SH_INC=C:\Program Files (x86)\Windows Kits\10\Include\%%D\shared"
        goto :found_sdk_inc
    )
)
:found_sdk_inc

if /I "%CONFIG%"=="Release" (
    set "OPT_FLAGS=/O2 /DNDEBUG /MT"
) else (
    set "OPT_FLAGS=/Od /Zi /D_DEBUG /MDd"
)

set "INC_FLAGS=/I"%PROJ_DIR%\include" /I"%PROJ_DIR%\src""
if not "!SDK_UM_INC!"=="" set "INC_FLAGS=%INC_FLAGS% /I"!SDK_UM_INC!" /I"!SDK_SH_INC!""

set "LINK_FLAGS=/DLL /OUT:"%OUT_DIR%\ElectroFlow.NativeBridge.dll" /IMPLIB:"%OUT_DIR%\ElectroFlow.NativeBridge.lib""
if not "!SDK_UM_LIB!"=="" set "LINK_FLAGS=%LINK_FLAGS% /LIBPATH:"!SDK_UM_LIB!""

cl.exe /nologo /std:c++20 /EHsc /W4 /WX- %OPT_FLAGS% /DELECTROFLOW_NATIVE_EXPORTS %INC_FLAGS% /Fo:"%OBJ_DIR%\\" /Fd:"%OUT_DIR%\ElectroFlow.NativeBridge.pdb" "%PROJ_DIR%\src\*.cpp" /link %LINK_FLAGS% kernel32.lib
exit /b %ERRORLEVEL%
