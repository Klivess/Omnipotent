@echo off
::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::::
REM The line above is padding. A running batch file is read from disk line by line, and older copies
REM of this script pulled a new copy of themselves mid-run: the old reader resumes inside that line,
REM which is only a label, and then runs this script from here.
setlocal EnableExtensions

REM Run from a copy, so a pull that changes this script cannot change the lines still to be read.
if /i "%~1"=="--from-copy" goto main

REM One run at a time, whoever launched it: PowerShell keeps deploy.lock open while the copy runs. Windows
REM frees it if this window is closed, and the monitor and server started below do not inherit it, as they
REM would a handle from a cmd redirection. A second run changes nothing. The block is read whole before it
REM runs, for the same reason as the copy, so everything up to its exit must stay inside it.
set "REPO=%~dp0"
set "DEPLOY_SCRIPT=%~f0"
if not exist "%REPO%serverBuild\deploy-state" mkdir "%REPO%serverBuild\deploy-state"
(
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -Command "$state = $env:REPO + 'serverBuild\deploy-state\'; try { $lock = [IO.File]::Open($state + 'deploy.lock', 'OpenOrCreate', 'Write', 'None') } catch { $e = $_.Exception.GetBaseException(); if ($e.HResult -eq -2147024864) { [Console]::WriteLine('An update is already under way. This one was not started.') } else { [Console]::WriteLine('The update was not started, deploy.lock could not be opened: ' + $e.Message) }; exit 1 }; $run = $state + 'update-running.bat'; try { [IO.File]::Copy($env:DEPLOY_SCRIPT, $run, $true) } catch { $run = $env:DEPLOY_SCRIPT }; try { & $run --from-copy } finally { $lock.Dispose() }"
PAUSE
exit /b 0
)

:main
cd /d "%REPO%"
if errorlevel 1 exit /b 1
set "STATE=%REPO%serverBuild\deploy-state"
if not exist "%STATE%" mkdir "%STATE%"
set "STEP=start"
set "DETAIL="
set "HEADSHA="
call :write_status running

REM This runs as Administrator: a hook or file monitor set in .git must not run with it.
set "GIT_CONFIG_COUNT=2"
set "GIT_CONFIG_KEY_0=core.hooksPath"
set "GIT_CONFIG_VALUE_0=NUL"
set "GIT_CONFIG_KEY_1=core.fsmonitor"
set "GIT_CONFIG_VALUE_1=false"

REM The commit to deploy: the one OmniUpdater announced, or origin/master when started by hand.
set "TARGET=origin/master"
if defined OMNIPOTENT_DEPLOY_SHA set "TARGET=%OMNIPOTENT_DEPLOY_SHA%"

REM 1. Bring the tree to that commit while the server keeps running. Nothing is stopped unless the
REM    tree is an unmodified copy of it: local edits, untracked sources or local commits refuse the deploy.
set "STEP=git fetch"
git fetch origin +refs/heads/master:refs/remotes/origin/master
if errorlevel 1 goto fail_untouched

set "STEP=check that %TARGET% is on origin/master"
git merge-base --is-ancestor "%TARGET%" origin/master
if errorlevel 1 goto fail_untouched

set "STEP=check the working tree"
git status --porcelain --untracked-files=no > "%STATE%\tree-changes.txt"
if errorlevel 1 goto fail_untouched
git status --porcelain --untracked-files=all -- Omnipotent OmnipotentProcessMonitor KliveLink KliveLink.Contracts KliveLink.InfectStub KliveLink.Native KliveLink.Portable KliveLink.Setup ":(icase)Directory.Build.props" ":(icase)Directory.Build.targets" ":(icase)Directory.Packages.props" ":(icase)global.json" ":(icase)NuGet.config" >> "%STATE%\tree-changes.txt"
if errorlevel 1 goto fail_untouched
for %%F in ("%STATE%\tree-changes.txt") do if %%~zF GTR 0 goto refuse_tree

set "STEP=check for local commits"
set "AHEAD="
for /f %%N in ('git rev-list --count %TARGET%..HEAD') do set "AHEAD=%%N"
if not defined AHEAD goto fail_untouched
if not "%AHEAD%"=="0" goto refuse_commits

set "STEP=git merge --ff-only %TARGET%"
git merge --ff-only "%TARGET%"
if errorlevel 1 goto fail_untouched
for /f %%H in ('git rev-parse HEAD') do set "HEADSHA=%%H"
if not defined HEADSHA goto fail_untouched
set "TARGETSHA="
for /f %%H in ('git rev-parse %TARGET%') do set "TARGETSHA=%%H"
if /i not "%HEADSHA%"=="%TARGETSHA%" goto refuse_commits

REM 2. Stop the server: ask it to stop its services (they save what is queued), then end it.
set "STEP=stop the server"
call :write_status running
taskkill /F /IM OmnipotentProcessMonitor.exe >nul 2>&1
del /q "%STATE%\shutdown.done" >nul 2>&1
call :is_running Omnipotent.exe
if errorlevel 1 goto stopped
> "%STATE%\shutdown.request" echo %HEADSHA%
set /a WAITED=0
:wait_for_clean_stop
if exist "%STATE%\shutdown.done" goto end_process
call :is_running Omnipotent.exe
if errorlevel 1 goto stopped
if %WAITED% GEQ 120 goto clean_stop_timeout
ping -n 2 127.0.0.1 >nul
set /a WAITED+=1
goto wait_for_clean_stop
:clean_stop_timeout
echo Omnipotent did not confirm a clean stop within 120 seconds; ending it anyway.
:end_process
taskkill /F /IM Omnipotent.exe >nul 2>&1
set /a WAITED=0
:wait_for_exit
call :is_running Omnipotent.exe
if errorlevel 1 goto stopped
if %WAITED% GEQ 30 goto stopped
ping -n 2 127.0.0.1 >nul
set /a WAITED+=1
goto wait_for_exit
:stopped
del /q "%STATE%\shutdown.request" >nul 2>&1
del /q "%STATE%\shutdown.done" >nul 2>&1

REM 3. Build. A failed build starts what serverBuild holds and records why.
set "KEPT=the previous build was started again"
> "%STATE%\last-build.log" echo Build of %HEADSHA%

REM Publish Omnipotent project
set "STEP=dotnet publish Omnipotent"
echo Publishing Omnipotent...
dotnet publish Omnipotent/Omnipotent.csproj --output serverBuild >> "%STATE%\last-build.log" 2>&1
if errorlevel 1 goto fail_build

set "KEPT=Omnipotent itself was updated and started"

REM Publish OmnipotentProcessMonitor project
set "STEP=dotnet publish OmnipotentProcessMonitor"
echo Publishing OmnipotentProcessMonitor...
dotnet publish OmnipotentProcessMonitor/OmnipotentProcessMonitor.csproj --output serverBuild >> "%STATE%\last-build.log" 2>&1
if errorlevel 1 goto fail_build

REM Publish KliveLink project
set "STEP=dotnet publish KliveLink"
echo Publishing KliveLink...
dotnet publish KliveLink/KliveLink.csproj --output serverBuild -r win-x64 -c Release /p:PublishSingleFile=true /p:CopyOutputSymbolsToPublishDirectory=false --self-contained true >> "%STATE%\last-build.log" 2>&1
if errorlevel 1 goto fail_build

set "STEP=done"
set "DETAIL=pulled, built and restarted"
call :write_status ok
goto start_server

:refuse_tree
set "DETAIL=the working tree has local changes, listed in serverBuild\deploy-state\tree-changes.txt; the server was not stopped"
call :write_status refused
type "%STATE%\tree-changes.txt"
goto left_running

:refuse_commits
set "DETAIL=HEAD has commits that are not in %TARGET%; the server was not stopped"
call :write_status refused
goto left_running

:fail_untouched
set "DETAIL=the step failed; the server was not stopped"
call :write_status failed
goto left_running

:fail_build
set "DETAIL=the build failed, see serverBuild\deploy-state\last-build.log; %KEPT%"
call :write_status failed
goto start_server

REM Nothing was stopped. If the server was not running anyway, start the build that is there.
:left_running
call :is_running Omnipotent.exe
if not errorlevel 1 goto report
call :is_running OmnipotentProcessMonitor.exe
if not errorlevel 1 goto report
if not exist "%REPO%serverBuild\OmnipotentProcessMonitor.exe" goto report

:start_server
REM The server inherits this environment: these are for this run only.
set "OMNIPOTENT_DEPLOY_SHA="
set "GIT_CONFIG_COUNT="
set "GIT_CONFIG_KEY_0="
set "GIT_CONFIG_VALUE_0="
set "GIT_CONFIG_KEY_1="
set "GIT_CONFIG_VALUE_1="
cd /d "%REPO%serverBuild"
cls
start OmnipotentProcessMonitor.exe

:report
echo.
echo Deploy step: %STEP%
echo %DETAIL%
exit /b 0

REM Errorlevel 0 when a process with this image name runs. CSV, as the table format cuts long names.
:is_running
tasklist /FI "IMAGENAME eq %~1" /NH /FO CSV 2>nul | "%SystemRoot%\System32\find.exe" /I "%~1" >nul
exit /b %ERRORLEVEL%

REM Writes last-deploy.txt whole (temp file, then replace), which the server reports.
:write_status
> "%STATE%\last-deploy.tmp" echo result=%~1
>> "%STATE%\last-deploy.tmp" echo step=%STEP%
>> "%STATE%\last-deploy.tmp" echo detail=%DETAIL%
>> "%STATE%\last-deploy.tmp" echo commit=%HEADSHA%
REM One retry: the server may be reading the old file at that moment.
move /y "%STATE%\last-deploy.tmp" "%STATE%\last-deploy.txt" >nul 2>&1
if not errorlevel 1 exit /b 0
ping -n 2 127.0.0.1 >nul
move /y "%STATE%\last-deploy.tmp" "%STATE%\last-deploy.txt" >nul 2>&1
exit /b 0
