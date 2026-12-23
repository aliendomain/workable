# Local packages and NuGet promotion

Use PowerShell 7.2+ and the .NET 10 SDK or a compatible newer SDK. The package version comes from [Directory.Build.props](../../Directory.Build.props). Keep [release notes](../../releases) and [the changelog](../../CHANGELOG.md) in sync. The assembly version is independent.

## Try a change locally

Run from the Workable repository root.

```powershell
./eng/Packages.ps1 -Offline
$feed = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Workable/feed'
$version = (Get-Content "$feed/current.txt" -Raw).Trim()
& "$feed/$version/tools/workos-dev" --version
```

Omit `-Offline` on the first run if third-party dependencies are missing from the default NuGet cache. The offline option restricts restore to the package cache and local artifacts and disables the online advisory check. The command builds Release, packs the solution's library packages and development tool under one fresh `MAJOR.MINOR.PATCH-local.<UTC timestamp>` version, checks package IDs, versions, dependencies and notes, restores a consumer in isolation and runs the installed tool. It updates `current.txt` only after success. No global tool, system NuGet source or remote publication is needed.

Pass the exact version and its directory to consumers. With a consumer that defines the WorkableVersion property, run the following from its project directory.

```powershell
dotnet build -c Release "-p:WorkableVersion=$version" --source "$feed/$version" --source "$HOME/.nuget/packages" -p:NuGetAudit=false
```

Check the application's `.deps.json` for a single Workable version. Keep any versions that running applications use. A local manifest identifies the base commit and archive digests. Local builds can include uncommitted changes and cannot be promoted.

## Verify a release candidate without publishing

Run the normal [CI](../../.github/workflows/ci.yml) restore, Release build and tests first. Use a fresh output directory each time. Candidate mode packs the existing Release binaries. Rebuild without a local package version override first.

```powershell
dotnet build Workable.slnx -c Release
dotnet test Workable.slnx -c Release --no-build --collect "XPlat Code Coverage"
./eng/Coverage.ps1
./eng/Packages.ps1 -Mode Candidate -Output ./artifacts/candidate
./eng/Test-Packages.ps1 -Candidate ./artifacts/candidate
```

CI checks branch coverage for the core report, SQL provider, WorkOS adapter and simulator. The promotion test copies the candidate, verifies the original, then checks rejection of a changed archive, missing package, incorrect revision and incorrect version. The checks compare SHA-256 hashes to the manifest. Artifact provenance comes from GitHub Actions and the selected workflow run. A manifest alone cannot prove origin.

## Publish once

1. Merge the reviewed changes and let CI finish on main. CI retains the validated packages and manifest for 14 days on main push runs. Pull request builds cannot supply a release.
2. Open **Actions → Publish NuGet → Run workflow** on main and enter the exact package version. The workflow finds a successful CI push for that revision. Enter a run ID only to select a particular successful run. A rerun must have uploaded the artifact for its latest attempt.
3. The [workflow](../../.github/workflows/publish-nuget.yml) checks the repository, workflow path, event, branch, revision and result. It verifies the downloaded package set again in the publishing job before NuGet trusted login. Configure the repository's `NUGET_USER` and a matching trusted publishing policy. Only the publish job receives OIDC permission.
4. Check the result for every package. NuGet pushes are individual operations. If a push partially succeeds, reconcile already published identities and digests before retrying. The job deliberately surfaces duplicate versions. An expired artifact requires new CI evidence for the current main commit.

Running the local commands does not dispatch GitHub Actions, create tags or publish packages.
