@echo off
setlocal
dotnet "%~dp0loopback-relay\ActorMirrorRelay.dll" --aaa-native-qa %*
set "AAA_QA_EXIT=%ERRORLEVEL%"
if not "%AAA_QA_EXIT%"=="0" pause
exit /b %AAA_QA_EXIT%
