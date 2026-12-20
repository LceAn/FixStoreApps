@echo off
rem ================================================================
rem  Build StoreAppGuard.exe with the built-in .NET Framework compiler.
rem  No SDK needed. XAML files are embedded as resources and loaded at
rem  run time (they are plain loose XAML, nothing to compile).
rem  app.ico is the exe icon and app-logo.png is the logo shown in the
rem  window; both are produced by ..\assets\make-logo.ps1.
rem ================================================================
setlocal
cd /d "%~dp0"
set FX=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FX%\csc.exe" set FX=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
if not exist "%FX%\csc.exe" (
    echo [ERROR] .NET Framework 4.x compiler not found.
    exit /b 1
)
if not exist "%~dp0app.ico" (
    echo [ERROR] app.ico not found. Run ..\assets\make-logo.ps1 first.
    exit /b 1
)
"%FX%\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /win32icon:"%~dp0app.ico" ^
  /out:"%~dp0StoreAppGuard.exe" ^
  /r:"%FX%\System.dll" /r:"%FX%\System.Core.dll" /r:"%FX%\System.Xml.dll" /r:"%FX%\System.Xaml.dll" ^
  /r:"%FX%\System.Drawing.dll" /r:"%FX%\WPF\WindowsBase.dll" /r:"%FX%\WPF\PresentationCore.dll" /r:"%FX%\WPF\PresentationFramework.dll" ^
  /resource:"Theme.xaml",StoreAppGuard.Theme.xaml /resource:"MainWindow.xaml",StoreAppGuard.MainWindow.xaml ^
  /resource:"app-logo.png",StoreAppGuard.Logo.png ^
  "*.cs"
if errorlevel 1 (
    echo [ERROR] build failed
    exit /b 1
)
echo [OK] built StoreAppGuard.exe
endlocal
