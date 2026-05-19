@echo off
rem 使用 dotnet CLI 编译（支持 SDK-style csproj 和 NuGet PackageReference）
dotnet build "D:\Soft\AI\trados-mcp\TradosWorker\TradosWorker.csproj" -c Release -v minimal
echo EXIT_CODE=%ERRORLEVEL%
