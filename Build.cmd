@echo off
cd /d "%~dp0"
dotnet run --project Tests -c Release || goto fail
dotnet publish RideLite -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts\win-x64 || goto fail
start "" "%~dp0artifacts\win-x64\RideLite.exe"
exit /b 0
:fail
echo Build failed. Check .NET 10 SDK and NuGet access.
pause
exit /b 1
