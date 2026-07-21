@echo off
chcp 65001 >nul
setlocal enabledelayedexpansion

REM ============================================================
REM  ATCP 仿真器 · 一键构建脚本
REM  用法:
REM    build.bat                构建 Release(默认); atcp.dll 缺失时自动用 CMake 构建核心库
REM    build.bat Debug          构建 Debug
REM    build.bat Release lib    构建 Release 并强制用 CMake 重建原生 atcp.dll
REM    build.bat lib            等价于 Release + 强制重建原生库
REM ============================================================

set "SIMDIR=%~dp0"
pushd "%~dp0.." & set "ROOT=%CD%" & popd

REM ---- 解析参数(顺序无关) ----
set "CONFIG=Release"
set "FORCELIB=0"
:parseargs
if "%~1"=="" goto :doneargs
if /I "%~1"=="Debug"   set "CONFIG=Debug"
if /I "%~1"=="Release" set "CONFIG=Release"
if /I "%~1"=="lib"     set "FORCELIB=1"
shift
goto :parseargs
:doneargs

echo ============================================================
echo   ATCP 仿真器构建   配置=%CONFIG%
echo   仓库根目录=%ROOT%
echo ============================================================

REM ---- 前置检查: dotnet ----
where dotnet >nul 2>nul
if errorlevel 1 (
    echo [错误] 未找到 dotnet SDK，请先安装 .NET 9 SDK 后重试。
    goto :fail
)

REM ---- 1/2: 原生核心库 atcp.dll ----
set "LIBDLL=%ROOT%\build\lib\Release\atcp.dll"
set "DOLIB=0"
where cmake >nul 2>nul
if errorlevel 1 (
    echo [1/2] 未检测到 cmake。
    if exist "%LIBDLL%" (
        echo       使用已存在的 atcp.dll，跳过原生库构建。
    ) else (
        echo [错误] 缺少 atcp.dll 且系统无 cmake，无法构建核心库。
        echo        请安装 CMake 后重试，或手动构建核心库以生成 build\lib\Release\atcp.dll。
        goto :fail
    )
) else (
    if "%FORCELIB%"=="1" (
        set "DOLIB=1"
    ) else if not exist "%LIBDLL%" (
        set "DOLIB=1"
    )
    if "!DOLIB!"=="1" (
        echo [1/2] 使用 CMake 构建原生核心库 atcp.dll ^(Release^) ...
        pushd "%ROOT%"
        cmake -B build -DBUILD_SHARED_LIBS=ON
        if errorlevel 1 ( popd ^& goto :fail )
        cmake --build build --config Release
        if errorlevel 1 ( popd ^& goto :fail )
        popd
    ) else (
        echo [1/2] atcp.dll 已存在，跳过原生库构建^(传入参数 lib 可强制重建^)。
    )
)

REM ---- 2/2: .NET 仿真解决方案 ----
echo [2/2] 构建 .NET 仿真解决方案 ^(%CONFIG%^) ...
dotnet build "%SIMDIR%ATCP.Simulator.sln" -c %CONFIG% --nologo
if errorlevel 1 goto :fail

echo.
echo ============================================================
echo   构建成功^!   配置=%CONFIG%
echo   控制中心 : simulator\SimControlCenter\bin\%CONFIG%\net9.0-windows\SimControlCenter.exe
echo   或分别运行 : SimMiddleware / SimUpper / SimLower
echo ============================================================
set "RC=0"
goto :end

:fail
echo.
echo [失败] 构建中断 ^(errorlevel=%errorlevel%^)。
set "RC=1"

:end
pause
exit /b %RC%
