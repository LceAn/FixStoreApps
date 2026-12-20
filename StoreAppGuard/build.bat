@echo off
rem ================================================================
rem  Build StoreAppGuard.exe with the built-in .NET Framework compiler.
rem  No SDK needed. XAML files are embedded as resources and loaded at
rem  run time (they are plain loose XAML, nothing to compile).
rem ================================================================
setlocal
cd /d "%~dp0"
set FX=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
if not exist "%FX%\csc.exe" set FX=%WINDIR%\Microsoft.NET\Framework\v4.0.30319
if not exist "%FX%\csc.exe" (
    echo [ERROR] .NET Framework 4.x compiler not found.
    exit /b 1
)
"%FX%\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 ^
  /out:"%~dp0StoreAppGuard.exe" ^
  /r:"%FX%\System.dll" /r:"%FX%\System.Core.dll" /r:"%FX%\System.Xml.dll" /r:"%FX%\System.Xml.Linq.dll" ^
  /r:"%FX%\System.Drawing.dll" /r:"%FX%\System.Xaml.dll" ^
  /r:"%FX%\WPF\WindowsBase.dll" /r:"%FX%\WPF\PresentationCore.dll" /r:"%FX%\WPF\PresentationFramework.dll" ^
  /resource:"Theme.xaml",StoreAppGuard.Theme.xaml /resource:"MainWindow.xaml",StoreAppGuard.MainWindow.xaml ^
  "*.cs"
if errorlevel 1 (
    echo [ERROR] build failed
    exit /b 1
)
echo [OK] built StoreAppGuard.exe
endlocal
