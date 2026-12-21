# AGENTS.md

This file provides context and instructions for AI agents working on the Mars repository.

## Repository Overview

MARS (Mass Accuracy Recalibration System) calibrates DIA mass spectrometry data, primarily
from the Thermo Stellar instrument. It learns the systematic part of the m/z error from
spectral library matches with gradient boosted trees, then subtracts it from every peak and
writes a corrected mzML.

MARS is the C# implementation under `dotnet/`. The Python implementation it was ported from
has been removed; see "The Python implementation is gone" below.

## Continuous Integration (CI/CD)

The repository uses GitHub Actions for CI/CD, defined in `.github/workflows/`.

### Workflows

1.  **.NET (`dotnet.yml`)** - the one that matters. Triggers on pushes and pull requests
    touching `dotnet/`.
    *   Builds and tests on ubuntu, windows and macos with `-warnaserror`.
    *   Packages both self-contained artifacts (`win-x64`, `linux-x64`) on every run, so
        packaging breaks surface here rather than at tag time. Windows and Linux x64 only:
        Thermo's `RawFileReader` cannot load in an arm64 process, so an arm64 MARS could not
        open a `.raw`, and there is no macOS release. Windows on Arm runs `win-x64` under
        emulation. The build-and-test matrix still covers macOS.
    *   Builds with the .NET 10 SDK. MARS targets `net10.0`, single target - there is no
        multi-targeting and no `MarsIncludeNet10` property any more.
    *   Runs **determinism** and the **vendored Osprey.ML drift guard** as separate jobs so
        a failure in either is unmistakable.

2.  **.NET release (`dotnet-release.yml`)** - triggers on a `v*` tag. Preflights that the
    tag, `<Version>` and the release notes agree before building anything, then publishes
    the five artifacts and the GitHub Release. Also runs manually to build artifacts without
    releasing.

There is no Python workflow and no PyPI workflow. Both went with the Python implementation.

## Common Development Tasks

From `dotnet/`:

*   **Build:** `dotnet build -c Release -warnaserror`
*   **Test:** `dotnet test -c Release`
*   **Single-file binary:** `dotnet publish MARS/MARS.csproj -c Release -r <rid>
    --self-contained true -p:PublishSingleFile=true`
*   **Check the matcher against the frozen reference:** `python dotnet/scripts/parity_digest.py
    check --csv <dump> --digest parity/golden/<run>.digest.json`. See `parity/README.md`; and
    `docs/python-parity.md` for how the reference was made, which needs a `v26.1.0` checkout to
    repeat.

### Building with vendor support

MARS reads its data from the vendor file directly - Thermo `.raw` spectra and, from the
same file's status log, the RF temperatures - through ProteoWizard's .NET 10 code. Since
ProteoWizard/pwiz#4658 (2026-10-07) that code is pwiz master itself, in the classic layout;
the old `pwiz-sharp/` draft branch is gone. `dotnet/pwiz-sharp.json` pins the commit. It is
why MARS targets `net10.0`: reference compatibility is forward-only.

Build with it. A MARS without pwiz is not a configuration anyone uses: it cannot open a
`.raw`, so it cannot read the data or its temperatures, and it cannot write a corrected file,
since pwiz writes every output format. `MARS_NO_PWIZ` still lets the code
compile without a checkout, and the plain CI matrix still builds that way (tests that write a
file return early there; the vendor job runs them), but do not design
or scope a feature around it, or describe pwiz as optional.

```
dotnet build -c Release -p:PwizDir=<path>/pwiz -p:IAgreeToVendorLicenses=true
```

`PwizDir` is the repository root (for example `C:/dev/pwiz`), not a `pwiz-sharp/`
subdirectory. Thermo's `RawFileReader` assembly is marked x64-only, so only an x64 process can
open a `.raw`. MARS is not built for arm64: `MARS.csproj` refuses an arm64 runtime identifier.
On an arm64 machine, publish `win-x64` (or `osx-x64`) and run it under emulation; a plain
`dotnet build`/`dotnet test` with no runtime identifier still runs natively for development.

Four things that are not obvious:

*   It needs the **full** pwiz working tree. Bruker reads its archives from `pwiz_aux` and
    pulls VC90 CRT files from `pwiz_tools/Shared/Lib`.
*   pwiz needs no `global.json` written for it, and writing one would break the build. The
    pwiz repository root carries one asking for SDK 10.0.100.
    MARS's own `dotnet/global.json` is a different thing and must stay: it holds MARS to
    SDK 10 (`latestFeature`). Without it the build takes the newest SDK installed, and once
    the GitHub Windows image shipped SDK 11.0.100 the vendor build failed inside pwiz's
    nested `dotnet run` (MSB4216, MSB4027) with nothing in MARS changed.
*   `dotnet/Directory.Build.rsp` carries a `WarningsNotAsErrors` that a single-file publish
    needs. It repeats pwiz's own list because a global property replaces rather than extends
    what a project sets; keep it in step with pwiz's root `Directory.Build.props`. That list
    keeps NuGet advisories soft, so `dotnet/Directory.Build.props` fences `WarningsNotAsErrors`
    with `TreatAsLocalProperty` and sets MARS's own list without them.
*   pwiz pins NuGet packages MARS cannot change, so an advisory against one fails pwiz's
    restore. The vendor workflows pass `-p:TreatWarningsAsErrors=false` (and, where they
    also pass `-warnaserror`, `-warnnotaserror:NU1903`) to stop pwiz's promotion, and
    `dotnet/Directory.Build.props` fences that with `TreatAsLocalProperty` so MARS's own
    projects keep warnings fatal. What MARS **ships** is guarded separately:
    `MARS.Pwiz.csproj` sets `NuGetAuditMode` to `all` when pwiz is present, so any vulnerable
    version that reaches the binary fails the build whoever declared it, and it overrides
    pwiz's stale `System.Security.Cryptography.Xml` 8.0.4 pin with a patched 10.0.x. To fix
    a new advisory, override the package there with a patched version - do not relax the
    whole-graph audit, and do not reach for `-p:NuGetAudit=false`, which stops the audit
    rather than its promotion. `dotnet list package --vulnerable` is no substitute: it does
    not see packages that arrive through a project reference.

The scripts under `dotnet/scripts/` are Python. `parity_digest.py` is standard library only;
the two comparators need `pip install -r dotnet/scripts/requirements.txt`. There is no package
to install - `pyproject.toml` went with the Python implementation.

## Release Notes

One rolling draft, `release-notes/RELEASE_NOTES_next.md`. `release-notes/README.md` is the
authoritative process; the short version:

*   **Append to the draft as you land changes.** It is renamed to
    `RELEASE_NOTES_v{version}.md` at release time and published verbatim as the GitHub
    Release description, so write it for the people reading the Releases page.
*   **Never edit a released notes file.** Versioned files record what shipped.
*   **Be specific:** what was fixed and why, with numbers where they exist.
*   **Group related changes:** New Features, Bug Fixes, Performance, Breaking Changes.
*   **Flag anything that changes written output.** Corrected mzML files may already be in
    downstream pipelines.

## Documentation

*   `docs/` is the detailed documentation: the algorithm, the model and training, library
    guidance, the mzML output contract, the parity harness, and the port
    specification. Update these when behaviour changes, not just the code comments.
*   `README.md` is what a new user reads first. `README-python.md` documents the Python
    implementation that was removed, and says where to find it; leave it as a signpost rather
    than extending it.

## The Python implementation is gone

The C# implementation under `dotnet/` **is** MARS. The Python one it was ported from was
removed after `v26.1.0`, so that nobody reaches for it by accident. It is not lost: `v26.1.0`
and every earlier tag carry it, along with the harness that drove it.

Do not port a Python quirk into C# without checking `docs/dotnet-port-spec.md` section 10a
first - four of them are known defects that C# deliberately does not reproduce.

**The parity check still exists, and still matters.** Fragment matching and every model feature
were verified against the Python implementation row by row before it went, and that verification
is frozen in `parity/golden/` as a digest per file of the reference cohort. If you change the
matcher or a feature, re-run it:

    python dotnet/scripts/parity_digest.py check --csv <dump> --digest parity/golden/<run>.digest.json

A digest that trips means the matcher's output moved. That is what a deliberate change to the
matcher does, so it is a prompt to justify the change and regenerate the digest - not to revert.
What it must not be is ignored. See `parity/README.md`, which also says what the reference does
not cover.

It cannot be extended. New reference data would need the Python implementation, which now means
checking out a tag.

## Versioning

`YY.feature.patch`, starting at `26.1.0`. The version lives in exactly one place,
`dotnet/Directory.Build.props` (`<Version>`), and changes only at release time. The
`0.1.x` line was the Python package. `release-notes/README.md` is the authoritative
process; pushing a `v{version}` tag builds every artifact and creates the GitHub Release.

## Style Guidelines

*   **No Emojis:** Do not use emojis in any output, documentation, source code comments, or Jupyter notebooks. Keep all text professional and plain.
