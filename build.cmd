@echo off
rem 用系统自带的 .NET Framework 4.8 编译器构建，不需要安装 .NET SDK。
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo 找不到 .NET Framework 编译器 csc.exe
  exit /b 1
)

if not exist "%~dp0bin" mkdir "%~dp0bin"

"%CSC%" /nologo /target:winexe /platform:anycpu /optimize+ ^
  /out:"%~dp0bin\TaskbarMeter.exe" ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  "%~dp0src\*.cs"

if errorlevel 1 (
  echo 构建失败
  exit /b 1
)
echo 构建完成: %~dp0bin\TaskbarMeter.exe
