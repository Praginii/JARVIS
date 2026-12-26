$ErrorActionPreference = 'Stop'
$env:JARVIS_DATA = Join-Path ([IO.Path]::GetTempPath()) ('jarvis-tests-' + [guid]::NewGuid())
$env:JARVIS_PIPE = 'jarvis-testing-' + [guid]::NewGuid()
$env:JARVIS_NO_KEYS='1'
$env:JARVIS_NO_SETUP='1'
$env:JARVIS_NO_SPAWN='1'
dotnet test (Join-Path $PSScriptRoot '../tests/Jarvis.Tests') -c Release --filter "FullyQualifiedName!~LiveVoiceTests&FullyQualifiedName!~PhoneTests&FullyQualifiedName!~MediaTests&FullyQualifiedName!~ConnectorTests&FullyQualifiedName!~PublicTests&FullyQualifiedName!~ExplainerTests.The_live_voice&FullyQualifiedName!~ExplainerTests.Speaking_over" --logger trx
exit $LASTEXITCODE
