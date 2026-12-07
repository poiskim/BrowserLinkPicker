@echo off
setlocal
pushd "%~dp0"
set "PICKER_CSC=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%PICKER_CSC%" set "PICKER_CSC=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%PICKER_CSC%" (
    echo The .NET Framework 4 C# compiler was not found.
    popd
    exit /b 1
)
"%PICKER_CSC%" /nologo /target:winexe /platform:anycpu /optimize+ /utf8output /langversion:5 /out:BrowserLinkPicker.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll BrowserLinkPicker.cs
set "PICKER_BUILD_EXIT=%ERRORLEVEL%"
popd
exit /b %PICKER_BUILD_EXIT%
