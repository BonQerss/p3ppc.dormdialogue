# Set Working Directory
Split-Path $MyInvocation.MyCommand.Path | Push-Location
[Environment]::CurrentDirectory = $PWD

Remove-Item "$env:RELOADEDIIMODS/p3ppc.dormdialogue/*" -Force -Recurse
dotnet publish "./p3ppc.dormdialogue.csproj" -c Release -o "$env:RELOADEDIIMODS/p3ppc.dormdialogue" /p:OutputPath="./bin/Release" /p:ReloadedILLink="true"

# Restore Working Directory
Pop-Location