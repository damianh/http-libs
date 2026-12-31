param(
    [Parameter(Mandatory)]
    [ValidateSet('net10.0', 'net11.0')]
    [string] $Framework,

    [Parameter(Mandatory)]
    [ValidateSet('linux-x64', 'win-x64')]
    [string] $RuntimeIdentifier
)

$ErrorActionPreference = 'Stop'
$artifacts = Join-Path $PSScriptRoot obj $RuntimeIdentifier $Framework
$extension = if ($RuntimeIdentifier -eq 'win-x64') { '.exe' } else { '' }

# dotnet/extensions#5624: the console's explicit metadata serializer does not use this fallback.
$factory = 'Microsoft\.Extensions\.Caching\.Hybrid\.Internal\.DefaultJsonSerializerFactory'
$knownHybridWarnings = '^ILC\s*:\s*(?:Trim|AOT) analysis warning (?:' + (@(
    "IL(?:2026|3050): $factory\.SystemDefaultJsonOptions\.get: Using member 'System\.Text\.Json\.JsonSerializerOptions\.Default\.get'"
    ('IL(?:2026|3050): {0}\.DefaultJsonSerializer`1\.Microsoft\.Extensions\.Caching\.Hybrid\.IHybridCacheSerializer<T>\.(?:Serialize|Deserialize)\([^)]+\): Using member ''System\.Text\.Json\.JsonSerializer\.(?:Serialize|Deserialize)<T>\(' -f $factory)
    "IL2070: $factory\.IsFieldOnlyType\([^)]+\): .* in call to 'System\.Type\.Get(?:Interfaces|Properties|Fields)\("
) -join '|') + ')'

foreach ($consumer in 'ConsoleSmoke', 'AspNetCoreSmoke') {
    $project = Join-Path $PSScriptRoot $consumer "$consumer.csproj"
    $publish = Join-Path $artifacts publish $consumer
    Write-Host "Publishing $consumer for $Framework / $RuntimeIdentifier"
    if ($consumer -eq 'ConsoleSmoke') {
        $unexpectedWarning = $false
        dotnet publish $project -c Release -f $Framework -r $RuntimeIdentifier --artifacts-path $artifacts -o $publish --tl:off `
            -p:IlcTreatWarningsAsErrors=false -p:TrimmerSingleWarn=false 2>&1 | ForEach-Object {
                if ($_ -match '\b(?:warning(?:\s+[A-Z]+\d+)?|IL\d{4})\s*:' -and $_ -notmatch $knownHybridWarnings) {
                    $unexpectedWarning = $true
                    Write-Host "Unexpected publish warning: $_"
                } else {
                    Write-Host $_
                }
            }
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        if ($unexpectedWarning) { throw 'ConsoleSmoke publish emitted an unexpected warning.' }
    } else {
        dotnet publish $project -c Release -f $Framework -r $RuntimeIdentifier --artifacts-path $artifacts -o $publish --tl:off -warnaserror
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    & (Join-Path $publish "$consumer$extension")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
