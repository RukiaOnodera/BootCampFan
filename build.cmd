@echo off
rem Builds app\BootCampFan.exe. Needs the .NET 10 SDK; NuGet packages are restored automatically.
rem Intermediate files go to %TEMP%: the XAML compiler fails on paths longer than 260 characters.
rem Extra arguments are passed on to "dotnet publish".
setlocal
cd /d "%~dp0"
set "WORK=%TEMP%\BootCampFan-build"
"%ProgramFiles%\dotnet\dotnet.exe" publish src\BootCampFan.csproj -c Release -o app --nologo -v minimal ^
 "-p:BaseIntermediateOutputPath=%WORK%\obj/" "-p:BaseOutputPath=%WORK%\bin/" %*
exit /b %ERRORLEVEL%
