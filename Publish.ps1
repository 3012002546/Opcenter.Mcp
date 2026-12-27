[CmdletBinding()]
param([switch]$IncludeDemo)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $folder = if ($IncludeDemo) { 'artifacts/demo' } else { 'artifacts/server' }
    dotnet publish src/Opcenter.Mcp/Opcenter.Mcp.csproj -c Release -r win-x64 --self-contained true -o $folder
    if ($LASTEXITCODE) { throw 'Opcenter.Mcp publish failed.' }

    $plugins = New-Item -Path "$folder/plugins" -ItemType Directory -Force
    if ($IncludeDemo) {
        dotnet build samples/Factory.WebApi/Factory.WebApi.csproj -c Release
        if ($LASTEXITCODE) { throw 'Factory.WebApi build failed.' }
        foreach ($ext in 'dll', 'xml') {
            Copy-Item -LiteralPath "samples/Factory.WebApi/bin/Release/net6.0/Factory.WebApi.$ext" -Destination $plugins.FullName
        }
        Write-Host "Run ./$folder/Opcenter.Mcp.exe --environment Demo"
    } else {
        Write-Host "Run ./$folder/Opcenter.Mcp.exe"
    }
}
finally {
    Pop-Location
}
