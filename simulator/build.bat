@echo off
chcp 65001 >nul
setlocal DisableDelayedExpansion

REM ============================================================
REM  ATCP 仿真器 · 一键构建脚本
REM  用法:
REM    build.bat                构建 Release（默认），先增量构建 atcp.dll
REM    build.bat Debug          构建 Debug
REM    build.bat Release lib    构建 Release 及所有原生目标（包括已启用的测试）
REM    build.bat lib            等价于 Release lib
REM    build.bat --pause        构建后始终暂停(适用于双击运行)
REM  注意:
REM    CI 环境或非交互终端下自动跳过 pause，直接返回退出码。
REM    Windows 下手动构建: dotnet build simulator/ATCP.Simulator.sln -c Release
REM                    (需先经 cmake 生成 atcp.dll)
REM ============================================================

set "SIMDIR=%~dp0"
pushd "%~dp0.." || exit /b 1
set "ROOT=%CD%"
popd

REM ---- 解析参数(顺序无关) ----
set "CONFIG=Release"
set "FORCELIB=0"
set "PAUSEMODE=auto"
:parseargs
if "%~1"=="" goto :doneargs
if /I "%~1"=="Debug"    set "CONFIG=Debug"
if /I "%~1"=="Release"  set "CONFIG=Release"
if /I "%~1"=="lib"      set "FORCELIB=1"
if /I "%~1"=="--pause"  set "PAUSEMODE=always"
shift
goto :parseargs
:doneargs

echo ============================================================
echo   ATCP 仿真器构建   配置=%CONFIG%
echo   仓库根目录=%ROOT%
echo ============================================================

REM ---- 前置检查: dotnet ----
dotnet --version >nul 2>nul
if errorlevel 1 (
    echo [错误] 未找到 dotnet SDK，请先安装 .NET 9 SDK 后重试。
    goto :fail
)

REM ---- 1/2: 原生核心库 atcp.dll ----
set "LIBDLL=%ROOT%\build\lib\%CONFIG%\atcp.dll"
if not exist "%LIBDLL%" if exist "%ROOT%\build\lib\atcp.dll" set "LIBDLL=%ROOT%\build\lib\atcp.dll"
REM where 可能漏掉 PATH 中实际能启动的程序，直接验证工具。
cmake --version >nul 2>nul
if errorlevel 1 (
    if "%FORCELIB%"=="1" (
        echo [错误] 已指定 lib，但无法运行 CMake。
        goto :fail
    )
    if not exist "%LIBDLL%" (
        echo [错误] 缺少 %CONFIG% 版 atcp.dll，且无法运行 CMake。
        goto :fail
    )
    echo [1/2] 无法运行 CMake，使用已有原生库。
) else (
    echo [1/2] 增量构建 %CONFIG% 版 atcp.dll ...
    cmake -S "%ROOT%" -B "%ROOT%\build" -DBUILD_SHARED_LIBS=ON -DCMAKE_BUILD_TYPE=%CONFIG%
    if errorlevel 1 goto :fail
    if "%FORCELIB%"=="1" (
        cmake --build "%ROOT%\build" --config %CONFIG%
    ) else (
        cmake --build "%ROOT%\build" --config %CONFIG% --target atcp
    )
    if errorlevel 1 goto :fail
)

REM ---- 2/2: .NET 仿真解决方案 ----
echo [2/2] 构建 .NET 仿真解决方案 ^(%CONFIG%^) ...
dotnet build "%SIMDIR%ATCP.Simulator.sln" -c %CONFIG% --nologo
if errorlevel 1 goto :fail

echo.
echo ============================================================
echo   构建成功^!   配置=%CONFIG%
echo   单一应用(已合并) : simulator\SimControlCenter\bin\%CONFIG%\net9.0-windows\SimControlCenter.exe
echo   上下位机和信道在进程内通过内存互联。无头自检请运行 SimControlCenter.exe --selftest
echo ============================================================
set "RC=0"
goto :end

:fail
echo.
echo [失败] 构建中断 ^(errorlevel=%errorlevel%^)。
set "RC=1"

:end
REM ---- 智能 pause: 仅在交互式会话或显式 --pause 时暂停 ----
if "%PAUSEMODE%"=="always" (
    pause
) else if not defined CI (
    REM 检查标准输入是否为终端（非管道/重定向）
    powershell -NoProfile -Command "if([Console]::IsInputRedirected){exit 1}else{exit 0}" >nul 2>nul
    if not errorlevel 1 pause
)
exit /b %RC%
