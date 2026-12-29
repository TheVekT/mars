$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$output = 'artifacts/velopack'
$payload = 'artifacts/publish/win-x64'
New-Item -ItemType Directory -Path $output, 'artifacts/release' | Out-Null
Invoke-WebRequest $env:FFMPEG_URL -OutFile artifacts/ffmpeg.zip
if ((Get-FileHash artifacts/ffmpeg.zip).Hash -ne $env:FFMPEG_SHA256) { throw 'FFmpeg SHA-256 mismatch' }
Expand-Archive artifacts/ffmpeg.zip artifacts/ffmpeg
$ffmpeg = Get-ChildItem artifacts/ffmpeg -Directory
Copy-Item "$ffmpeg/bin/ffmpeg.exe", "$ffmpeg/bin/ffplay.exe" $payload
Copy-Item "$ffmpeg/LICENSE" "$payload/FFmpeg-LICENSE.txt"
Copy-Item "$ffmpeg/README.txt" "$payload/FFmpeg-README.txt"

dotnet tool install vpk --version $env:VELOPACK_VERSION --tool-path artifacts/tools
$current = [System.Management.Automation.SemanticVersion]$env:MARS_VERSION
$pages = gh api --paginate --slurp "repos/$env:GITHUB_REPOSITORY/releases?per_page=100" | Out-String | ConvertFrom-Json -NoEnumerate
$previous = $null
foreach ($page in $pages) {
    foreach ($release in $page) {
        if ($release.draft -or ($release.prerelease -and !$current.PreReleaseLabel) -or $release.tag_name -cnotmatch '^v[0-9]') { continue }
        $version = $release.tag_name.Substring(1) -as [System.Management.Automation.SemanticVersion]
        if (!$version -or $version -ge $current -or ($previous -and $version -le $previous.Version)) { continue }
        $asset = $release.assets | Where-Object name -CEQ "MARS-$version-full.nupkg"
        if ($asset) { $previous = @{ Tag = $release.tag_name; Version = $version; Asset = $asset } }
    }
}
if ($previous) {
    $name = $previous.Asset.name
    gh release download $previous.Tag --dir $output --pattern $name
    $digest = (Get-FileHash "$output/$name").Hash
    if ($previous.Asset.digest -and $previous.Asset.digest -ne "sha256:$digest") { throw 'Prior nupkg SHA-256 mismatch' }
} else {
    Write-Host 'No compatible previous full nupkg; building a full-only release.'
}

# --noInst suppresses both installers in 1.2.161. Stage only the MSI, never the Setup.exe.
& artifacts/tools/vpk.exe pack --packId MARS --packVersion $env:MARS_VERSION --packDir $payload `
    --mainExe Mars.Daemon.exe --runtime win-x64 --channel win --outputDir $output `
    --msi --instLocation PerMachine --shortcuts None --noPortable --delta BestSpeed

$msi = @(Get-ChildItem $output -Filter *.msi)
if ($msi.Count -ne 1) { throw 'Expected one PerMachine MSI from vpk.' }
& "$PSScriptRoot/msi.ps1" $msi[0].FullName
$full = "MARS-$env:MARS_VERSION-full.nupkg"
if (!(Test-Path "$output/$full")) { throw "Missing $full" }
$feed = Get-Content -Raw "$output/releases.win.json" | ConvertFrom-Json
$feed.Assets = @($feed.Assets | Where-Object Version -CEQ $env:MARS_VERSION)
if (!($feed.Assets.FileName -ccontains $full)) { throw 'Update feed is missing the full package.' }
$feed | ConvertTo-Json -Depth 10 | Set-Content -Encoding utf8 artifacts/release/releases.win.json
Get-Content "$output/RELEASES" | Where-Object { ($_ -split '\s+')[1] -ceq $full } |
    Set-Content -Encoding utf8 artifacts/release/RELEASES
if (!(Test-Path artifacts/release/RELEASES)) { throw 'Legacy update feed was not generated.' }
foreach ($asset in $feed.Assets) { Copy-Item "$output/$($asset.FileName)" artifacts/release }
Copy-Item $msi[0].FullName artifacts/release
