@echo off
rem Builds bin\KioskUser.exe and bin\KioskAdmin.exe with the C# compiler included in Windows (.NET Framework 4.x).
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo .NET Framework 4.x compiler not found.
    exit /b 1
)
cd /d "%~dp0"
if not exist bin mkdir bin

"%CSC%" /nologo /target:winexe /optimize+ /out:bin\KioskUser.exe ^
    /r:System.Windows.Forms.dll /r:System.Drawing.dll src\KioskUser.cs src\Signing.cs || exit /b 1
"%CSC%" /nologo /target:winexe /optimize+ /out:bin\KioskAdmin.exe ^
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.Security.dll ^
    src\KioskAdmin.cs src\Signing.cs || exit /b 1

echo Built bin\KioskUser.exe and bin\KioskAdmin.exe
