@echo off
setlocal
call "%~dp0..\OcbModTemplate\translate.bat" --context-file "%~dp0.deepl.ctx" --source english --source-code en --redo "%~dp0Config" %*
set "TranslationExitCode=%errorlevel%"
pause
exit /b %TranslationExitCode%
