param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '../artifacts/SqlDeployStudio-win-x64.zip')
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$web = Join-Path $repository 'web'
$project = Join-Path $repository 'api/SqlDeploy.Api.csproj'
$archive = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)

npm ci --prefix $web
if ($LASTEXITCODE -ne 0) { throw 'Installing web dependencies failed.' }
npm run build --prefix $web
if ($LASTEXITCODE -ne 0) { throw 'Building the web UI failed.' }

$tempRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
$staging = [IO.Directory]::CreateTempSubdirectory('sql-deploy-publish-').FullName
if ((Split-Path -Parent $staging) -ne $tempRoot) { throw 'The publish staging directory is outside the expected temporary directory.' }
try {
    $publish = Join-Path $staging 'SqlDeployStudio'
    dotnet publish $project --configuration Release --runtime win-x64 --self-contained true --artifacts-path (Join-Path $staging 'build') --output $publish -p:StandaloneBuild=true
    if ($LASTEXITCODE -ne 0) { throw 'Publishing the standalone app failed.' }

    Copy-Item -LiteralPath (Join-Path $repository 'LICENSE') -Destination $publish
    Copy-Item -LiteralPath (Join-Path $repository 'docs/standalone.md') -Destination (Join-Path $publish 'README.md')
    $zip = Join-Path $staging 'SqlDeployStudio.zip'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($publish, $zip, 'Optimal', $true)
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $archive))
    Copy-Item -LiteralPath $zip -Destination $archive -Force
    Write-Output "Standalone package: $archive"
}
finally {
    Remove-Item -LiteralPath $staging -Recurse -Force
}
