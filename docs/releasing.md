# Releasing WinHotspot

Use a reviewed commit on `main`. The library, CLI and Python distribution ship together under one version. The CLI protocol has its own version. The examples below use `0.1.0`.

## Rehearse locally

Use a clean Windows x64 checkout with Git, PowerShell 7.3+, .NET 10 SDK, Python 3.13 and Node.js 22. Install the .NET 8 runtime as well to cover both consumer runtimes. Start at the repository root.

```powershell
python -m venv .venv
$python = (Resolve-Path .venv/Scripts/python.exe).Path
& $python -m pip install build twine
./verify.ps1 -Python $python
./pack-release.ps1 -Python $python
& $python -m twine check --strict 'artifacts/release/0.1.0/*.whl' 'artifacts/release/0.1.0/*.tar.gz'
```

Stop on any failure. The scripts use simulated sessions and make no changes to the radio. Staging verifies the NuGet packages, extracts and runs both x64 CLIs, inspects the ARM64 executable header and runs an isolated wheel installation against the self-contained x64 CLI. ARM64 still needs runtime validation. Rerun both scripts after changing commits.

## Review and publish a GitHub Release

1. Align [the product version](../Directory.Build.props), [consumer reference](../examples/Consumer/Consumer.csproj), [Python version](../pyproject.toml), package quickstarts and [changelog](../CHANGELOG.md). Review the [compatibility evidence](compatibility.md) for this version and label experimental builds. Check package name ownership before promising registry availability.
2. Merge after the Windows checks pass. Verify the resulting commit on `main`. Create the annotated tag `v0.1.0` on that exact commit and push only that tag. Tagging starts [Windows verification](../.github/workflows/windows.yml). It does not publish a release.
3. Download the **tag run** artifact named `WinHotspot-0.1.0-<commit>` and extract it into an empty directory. Confirm the tag and commit match the approved build. Run the following in the extracted directory. Save the final manifest digest for the publishing workflow.

```powershell
$entries = Get-Content -LiteralPath SHA256SUMS.txt
if ($entries.Count -ne 7) { throw 'Expected seven assets' }
foreach ($line in $entries) {
    if ($line -notmatch '^([0-9a-f]{64})  ([a-z0-9][a-z0-9.-]+)$') { throw 'Invalid manifest' }
    $expected, $name = $Matches[1], $Matches[2]
    if ((Get-FileHash -LiteralPath $name).Hash -ne $expected) { throw "Hash mismatch for $name" }
}
(Get-FileHash -LiteralPath SHA256SUMS.txt).Hash
```

4. Draft a release on the existing tag with the corresponding changelog section. Link to the tagged compatibility and migration documents using full URLs. Identify the self-contained x64 ZIP as the default download, the smaller .NET 10 alternative and experimental ARM64 build. Explain that the Python wheel requires the CLI.
5. Attach the three CLI ZIPs, NuGet package and symbols, Python wheel and source distribution, and `SHA256SUMS.txt` individually. Review the eight attachments, then publish. Keep the tag and binaries immutable. Publish a new patch version for corrections.

## Optional registry distribution

Set up each registry once before the first upload. Create GitHub environments `nuget` and `pypi`, restrict deployments to `main` and configure release reviewers. Use owner `PrinceEGY`, repository `WinHotspot` and workflow filename `publish.yml` in each registry's trust policy.

- [NuGet trusted publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) uses environment `nuget`. Set its GitHub environment secret `NUGET_USER` to the nuget.org profile name. The login action obtains a short-lived key.
- [PyPI trusted publishing](https://docs.pypi.org/trusted-publishers/creating-a-project-through-oidc/) uses environment `pypi`. For a new project, configure a pending publisher for `winhotspot`.

Run [Publish reviewed packages](../.github/workflows/publish.yml) manually on `main` for **one registry at a time**. Supply the published tag and the SHA-256 of the original manifest from the tag run. Check the inputs before approving. The workflow fetches the two matching files from the public release, verifies their hashes against that manifest and publishes without rebuilding.

Check the resulting registry page, symbols where applicable and installation from a fresh consumer. If an upload partially succeeds, inspect the registry before retrying. Never overwrite or silently skip an existing version. A GitHub Release can stand alone while registry setup is pending.
