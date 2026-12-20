# Run from the repository root before invoking MSBuild. SDK globs can pick up
# even gitignored files, so inspect source trees without Git's ignore rules.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$untracked = git ls-files --others -- src tests examples ':(top,glob)*.props' ':(top,glob)*.targets' `
    ':(exclude,glob)*/*/obj/**' ':(exclude,glob)*/*/bin/**' |
    Where-Object { $_ -match '\.(cs|csproj|props|targets|resx|py|ps1|mjs|json)"?$' }
if ($untracked) {
    throw "Untracked build input(s) found. Stage intended files or move them outside the build tree: $untracked"
}
