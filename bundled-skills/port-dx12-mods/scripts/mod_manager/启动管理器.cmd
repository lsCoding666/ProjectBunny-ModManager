@echo off
setlocal
set "APP_EXE="

rem 1. Explicit environment variable
if defined PROJECT_BUNNY_MANAGER_EXE if exist "%PROJECT_BUNNY_MANAGER_EXE%" set "APP_EXE=%PROJECT_BUNNY_MANAGER_EXE%"
if not defined APP_EXE if defined PROJECT_BUNNY_MANAGER_DIR if exist "%PROJECT_BUNNY_MANAGER_DIR%\ProjectBunnyModManager.exe" set "APP_EXE=%PROJECT_BUNNY_MANAGER_DIR%\ProjectBunnyModManager.exe"

rem 2. Auto-registered runtime.json under %LOCALAPPDATA%\DX12ModManager\
if not defined APP_EXE if exist "%LOCALAPPDATA%\DX12ModManager\runtime.json" (
    for /f "usebackq delims=" %%I in (`powershell -NoProfile -Command "try { $j = Get-Content -LiteralPath '%LOCALAPPDATA%\DX12ModManager\runtime.json' -Raw | ConvertFrom-Json; if ($j.managerExePath -and (Test-Path -LiteralPath $j.managerExePath)) { $j.managerExePath } elseif ($j.installDirectory -and (Test-Path -LiteralPath (Join-Path $j.installDirectory 'ProjectBunnyModManager.exe'))) { Join-Path $j.installDirectory 'ProjectBunnyModManager.exe' } } catch {}"`) do set "APP_EXE=%%I"
)

rem 3. Relative parent check (when running inside bundled-skills\port-dx12-mods\scripts\mod_manager\)
if not defined APP_EXE if exist "%~dp0..\..\..\..\ProjectBunnyModManager.exe" set "APP_EXE=%~dp0..\..\..\..\ProjectBunnyModManager.exe"

rem 4. PATH lookup
if not defined APP_EXE (
    for /f "delims=" %%I in ('where ProjectBunnyModManager.exe 2^>nul') do if not defined APP_EXE set "APP_EXE=%%I"
)

if not defined APP_EXE (
    echo [错误] 找不到 Project Bunny DX12 Mod 管理器（ProjectBunnyModManager.exe）。
    echo 请先直接双击运行一次 ProjectBunnyModManager.exe（会自动登记本机路径），
    echo 或设置环境变量 PROJECT_BUNNY_MANAGER_EXE 指向管理器程序。
    pause
    exit /b 1
)

start "" "%APP_EXE%" %*
if errorlevel 1 (
    echo [错误] 启动 Project Bunny DX12 Mod 管理器失败（错误码 %errorlevel%）。
    pause
    exit /b %errorlevel%
)
exit /b 0
