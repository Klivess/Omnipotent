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
set "STAGE=0"
set "LINEOPEN="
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
call :stage 1 "Fetching origin/master"
git fetch origin +refs/heads/master:refs/remotes/origin/master
if errorlevel 1 goto fail_untouched

set "STEP=check that %TARGET% is on origin/master"
call :stage 2 "Checking the commit and the working tree"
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
call :stage 3 "Updating the working tree"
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
call :stage 4 "Stopping the server"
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
call :wait_bar %WAITED% 120 "for its services to save"
ping -n 2 127.0.0.1 >nul
set /a WAITED+=1
goto wait_for_clean_stop
:clean_stop_timeout
call :end_line
echo Omnipotent did not confirm a clean stop within 120 seconds; ending it anyway.
:end_process
call :end_line
taskkill /F /IM Omnipotent.exe >nul 2>&1
set /a WAITED=0
:wait_for_exit
call :is_running Omnipotent.exe
if errorlevel 1 goto stopped
if %WAITED% GEQ 30 goto stopped
call :wait_bar %WAITED% 30 "for the process to end"
ping -n 2 127.0.0.1 >nul
set /a WAITED+=1
goto wait_for_exit
:stopped
call :end_line
del /q "%STATE%\shutdown.request" >nul 2>&1
del /q "%STATE%\shutdown.done" >nul 2>&1

REM 3. Build. A failed build starts what serverBuild holds and records why.
set "KEPT=the previous build was started again"
> "%STATE%\last-build.log" echo Build of %HEADSHA%

REM Publish Omnipotent project
set "STEP=dotnet publish Omnipotent"
call :stage 5 "Publishing Omnipotent"
call :publish Omnipotent "Omnipotent/Omnipotent.csproj --output serverBuild"
if errorlevel 1 goto fail_build

set "KEPT=Omnipotent itself was updated and started"

REM Publish OmnipotentProcessMonitor project
set "STEP=dotnet publish OmnipotentProcessMonitor"
call :stage 6 "Publishing OmnipotentProcessMonitor"
call :publish OmnipotentProcessMonitor "OmnipotentProcessMonitor/OmnipotentProcessMonitor.csproj --output serverBuild"
if errorlevel 1 goto fail_build

REM Publish KliveLink project
set "STEP=dotnet publish KliveLink"
call :stage 7 "Publishing KliveLink"
call :publish KliveLink "KliveLink/KliveLink.csproj --output serverBuild -r win-x64 -c Release /p:PublishSingleFile=true /p:CopyOutputSymbolsToPublishDirectory=false --self-contained true"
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
call :stage 8 "Starting the server"
start OmnipotentProcessMonitor.exe

:report
echo.
if "%STEP%"=="done" (call :stage 9 "Finished") else echo The update did not finish.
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

REM Everything below only draws, except :publish. Nothing here may decide how a deploy goes.

REM Prints the overall bar: %1 is the stage now starting, so %1 - 1 of the 8 are behind it. 9 is the end.
:stage
set "STAGE=%~1"
setlocal EnableDelayedExpansion
set /a DONE=STAGE-1, FILLED=DONE*3, LEFT=24-FILLED, PERCENT=DONE*100/8
set "FULL=########################"
set "NONE=------------------------"
set "LABEL=Stage %STAGE% of 8: %~2"
if %STAGE% GTR 8 set "LABEL=%~2"
echo.
echo [!FULL:~0,%FILLED%!!NONE:~0,%LEFT%!] !PERCENT!%%  !LABEL!
exit /b 0

REM Redraws one line: %1 seconds waited of the %2 allowed. It fills towards the limit, and usually ends early.
:wait_bar
set "LINEOPEN=1"
setlocal EnableDelayedExpansion
set "CR="
for /f %%C in ('copy /z "%~f0" nul') do set "CR=%%C"
set /a FILLED=%~1*24/%~2, LEFT=24-FILLED
set "FULL=########################"
set "NONE=------------------------"
<nul set /p "=[!FULL:~0,%FILLED%!!NONE:~0,%LEFT%!] Waiting %~3, %~1 of at most %~2 seconds   !CR!"
exit /b 0

:end_line
if defined LINEOPEN echo.
set "LINEOPEN="
exit /b 0

REM Runs dotnet publish %2 into last-build.log and returns its exit code, with a bar while it runs.
REM dotnet reports no percentage, so the bar is time so far against the last publish of %1 that worked,
REM kept in publish-%1.seconds. Without one it shows the time only.
:publish
setlocal
set "PUBLISH_NAME=%~1"
set "PUBLISH_ARGS=%~2"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -Command "$q = [string][char]34; $log = $env:STATE + '\last-build.log'; $saved = $env:STATE + '\publish-' + $env:PUBLISH_NAME + '.seconds'; $last = 0; try { $last = [int][IO.File]::ReadAllText($saved) } catch { }; $i = New-Object Diagnostics.ProcessStartInfo; $i.FileName = $env:SystemRoot + '\System32\cmd.exe'; $i.Arguments = '/d /s /c ' + $q + 'dotnet publish ' + $env:PUBLISH_ARGS + ' >> ' + $q + $log + $q + ' 2>&1' + $q; $i.WorkingDirectory = $env:REPO; $i.UseShellExecute = $false; foreach ($n in 'PUBLISH_NAME', 'PUBLISH_ARGS') { $i.EnvironmentVariables.Remove($n) }; $w = [Diagnostics.Stopwatch]::StartNew(); try { $p = [Diagnostics.Process]::Start($i) } catch { [Console]::WriteLine($_.Exception.Message); exit 1 }; function Show($f, $t) { try { $f = [Math]::Max(0, [Math]::Min(24, $f)); $x = '    [' + ('#' * $f) + ('-' * (24 - $f)) + '] ' + $t; [Console]::Write([char]13 + $x.PadRight(78)) } catch { } }; function Clock($s) { '{0}:{1:00}' -f [Math]::Floor($s / 60), ($s %% 60) }; $live = -not [Console]::IsOutputRedirected; while (-not $p.WaitForExit(500)) { if ($live) { $s = [int][Math]::Floor($w.Elapsed.TotalSeconds); if ($last -le 0) { Show 0 ((Clock $s) + ' so far, no earlier time to compare with') } elseif ($s -lt $last) { $c = [Math]::Min(99, [Math]::Floor($s * 100 / $last)); Show ([Math]::Floor($c * 24 / 100)) ('about ' + $c + '%%, ' + (Clock $s) + ' of about ' + (Clock $last)) } else { Show 23 ('about 99%%, ' + (Clock $s) + ', longer than last time (' + (Clock $last) + ')') } } }; $code = $p.ExitCode; $s = [int][Math]::Ceiling($w.Elapsed.TotalSeconds); if ($code -eq 0) { try { [IO.File]::WriteAllText($saved, [string]$s) } catch { }; Show 24 ('100%%, done in ' + (Clock $s)) } else { Show 0 ('failed after ' + (Clock $s)) }; try { [Console]::WriteLine() } catch { }; exit $code"
exit /b %ERRORLEVEL%
