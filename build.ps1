# Thin wrapper over dotnet and Tools/Weft.Build. See build.sh for the commands.
param([Parameter(ValueFromRemainingArguments = $true)][string[]] $Args)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

if (Test-Path .env) {
    Get-Content .env | Where-Object { $_ -match '^\s*[^#\s][^=]*=' } | ForEach-Object {
        $k, $v = $_ -split '=', 2
        $v = $v.Trim()
        if ($v -match '^"(.*)"$' -or $v -match "^'(.*)'$") { $v = $Matches[1] }   # quoted, as in a shell
        [Environment]::SetEnvironmentVariable($k.Trim(), $v)
    }
}

$command = if ($Args.Count) { $Args[0] } else { 'build' }
$rest = @($Args | Select-Object -Skip 1)
switch ($command) {
    'build' { dotnet build Weft.slnx -c Debug }
    'test'  { dotnet test --solution Weft.slnx -c Debug }
    'native' { cmake -S Native -B Bin/native-build; cmake --build Bin/native-build --config Release }
    # The two tests are bash scripts: the bash of Git for Windows runs them.
    'test-shipped' { bash Tests/shipped-game.sh @rest }
    'test-dist' { bash Tests/release-archive.sh }
    'bench' {
        $filter = if ($rest.Count) { $rest[0] } else { '*' }
        $rest = @($rest | Select-Object -Skip 1)
        dotnet run --project Samples/Benchmarks -c Release -- --filter "$filter" --artifacts Bin/benchmarks @rest
    }
    'pack'  { dotnet run --project Source/Weft.Runtime -c Release -- --pack @rest }
    'export' { dotnet run --project Source/Weft.Runtime -c Release -- --export @rest }
    default { dotnet run --project Tools/Weft.Build -- @Args }
}
if ($LASTEXITCODE) { exit $LASTEXITCODE }
