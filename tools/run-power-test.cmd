@echo off
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo csc.exe not found
  exit /b 1
)

"%CSC%" /nologo /nowarn:0649 /target:exe /platform:anycpu ^
  /out:"%~dp0PowerCalcTest.exe" ^
  "%~dp0PowerCalcTest.cs" ^
  "%~dp0..\src\Sample.cs" ^
  "%~dp0..\src\PowerCalculator.cs" ^
  "%~dp0..\src\Log.cs"
if errorlevel 1 (
  echo build failed
  exit /b 1
)

"%~dp0PowerCalcTest.exe"
exit /b %errorlevel%
