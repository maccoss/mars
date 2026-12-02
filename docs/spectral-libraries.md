# Spectral libraries

MARS needs a source of **theoretical** fragment m/z values. Everything downstream depends on
that word: the label is `observed - theoretical`, so if the "theoretical" side carries
measurement error of its own, the model learns to reproduce someone else's calibration
rather than to remove yours.

Four sources are supported, and they differ in how well they satisfy that requirement.

| Source | Option | m/z quality | Notes |
|---|---|---|---|
| Skyline PRISM report | `--prism-report` | Theoretical | Recommended. `.csv` or `.parquet`. Carries per-replicate RT windows. |
| DIA-NN library | `--library lib.parquet` | Theoretical | Needs `report.parquet` for RT windows. |
| BiblioSpec `.blib` | `--library lib.blib` | Recomputed from sequence | Requires peak annotations, or theoretical peak m/z. Reads Osprey results. |
| PRISM report as `--library` | `--library report.csv` | Theoretical | Same reader as `--prism-report`. |

`--prism-csv` is still accepted and does the same thing. The option was named before the report
could arrive as anything but CSV.

## Skyline PRISM report (recommended)

**This is the report Skyline exports, not anything PRISM produces.** The name is easy to read
the wrong way round: [PRISM](https://github.com/maccoss/skyline-prism) consumes a
transition-level Skyline report and writes normalised peptide and protein quantities, and it is
the *input* to that - the same file, exported with the same template - that MARS wants. PRISM's
own output has no fragment m/z in it and is no use here.

A Skyline transition report exported with the
[PRISM report template](../Skyline-PRISM-Report/Skyline-PRISM.skyr). `Product Mz` is
Skyline's computed theoretical value, which is exactly what MARS wants, and `Start Time` /
`End Time` give a real per-peptide elution window rather than a guess.

### CSV or parquet

Skyline writes whichever the output name asks for - it picks parquet from a `.parquet`
extension - and PRISM asks for parquet, because it is far smaller: the five-file Stellar report
here is 19.6 MB as CSV and 1.5 MB as parquet. MARS reads either, and decides which by looking
at the file rather than at its name, so a report is a report whatever it has been called.

The parquet carries the same columns with the spaces removed - `ProductMz` for `Product Mz` -
and native types where the CSV has text. A report that has been through a converter and kept
the spaced names is also accepted; the distinction carries no meaning.

Nothing else changes. The same report read either way produces the same library, which is
asserted in the test suite, and on the reference cohort both give byte-identical QC output.

Required columns:

```
Peptide Modified Sequence Unimod Ids, Precursor Charge, Precursor Mz,
Fragment Ion, Product Charge, Product Mz, Start Time, End Time
```

Optional: `Area` (carried as library intensity), `Retention Time`, `Protein Accession`,
`File Name`, `Replicate Name`.

Rows whose `Fragment Ion` is `precursor` are skipped - MARS corrects fragments.

### Replicate filtering and de-duplication

A Skyline report lists every transition once per replicate. When several runs are processed
together, that means the same theoretical m/z appears many times over.

MARS matches the report's `File Name` (or `Replicate Name`) against the mzML files being
processed, trying an exact base-name match first and falling back to a substring test, and
then **collapses transitions that repeat across replicates**. The copies are exact
duplicates - identical theoretical m/z, identical ion annotation - so keeping them would
multiply matching work and training rows without adding information.

On the reference Astral plate this collapsed 1,462,106 duplicate transitions out of
2.2M rows, cutting matching work roughly threefold. Pass `--no-dedupe-library` to keep them.

> The Python implementation does not de-duplicate, which is why its Astral run reports
> 9.1M matches where the C# reports 4.2M. Duplicating every row uniformly does not change
> what the model learns.

Files this large stream rather than load: the reference plate report is 16.1 GB and
67,119,180 rows, read in 97 seconds.

## DIA-NN

Two files are needed, and they are not interchangeable:

- **the library parquet** - whatever `--out-lib` named it, such as `lib.parquet` or `report-lib.parquet`: the spectral library, carrying `Product.Mz`, `Fragment.Type`
  and the rest of the fragment information.
- **`report.parquet`** - the per-run identifications, carrying `RT.Start` and `RT.Stop`.

```bash
mars calibrate --mzml-dir runs/ \
  --library out/lib.parquet \
  --diann-report out/report.parquet
```

`report.parquet` is found automatically if it sits beside the library. Handing MARS a
`report.parquet` where the library belongs is the usual mistake, and the error message says
so by name rather than listing missing columns.

RT windows are widened across the runs being processed, so a spectrum from any of them falls
inside the window.

Decoys are dropped: DIA-NN writes the decoys it searched with into the library it generates,
flagged in a `Decoy` column, and a decoy's fragments are not in the sample, so anything one
matches is noise. Decoy rows in the report are likewise given no window. Entries the report
does not identify in the runs being processed are dropped too, since with no RT window they
would be tried against every spectrum of every run. The exception is a report that identifies
nothing in these runs at all - one written for other runs - where every entry is kept,
unwindowed, with a warning, as before.

The decoy column is found by name ignoring case, spaces and underscores, so `Decoy`,
`decoy`, `is_decoy` and `IsDecoy` all work, as integer 0/1 or boolean. The two rules back
each other up: with no decoy column at all, decoys are still dropped as long as the report
identifies anything in these runs, because the report never identifies a decoy. The log says
which applied - `N decoy precursors dropped (column 'Decoy')`, or that the library has no
decoy column - and warns when neither can work.

> This reader has been exercised against parquet files written by the test suite, not against
> real DIA-NN output. Treat the first run against a real DIA-NN result as a check of the
> reader as much as of the data.

### Compression codecs on Arm Windows

`Parquet.Net` delegates some codecs to a native library that is only published for
`win-x64`, `linux-x64`, `linux-arm64` and `osx-arm64`. On the remaining platform MARS ships
for - **Windows on Arm** - that library is absent, and parquet falls back to managed
implementations for most codecs:

| Codec | Without the native library |
|---|---|
| uncompressed, Snappy, Gzip, Brotli, Zstd | works |
| LZ4, LZO | fails: "No compression codec for LZ4 is available on this platform" |

Snappy is parquet's usual default, and what both DIA-NN and Skyline write, so this is
unlikely to bite. If it does, the message names the codec, and the fix is to read the file on
another platform or re-export it with Snappy.

This applies to **any** parquet MARS reads, which includes a Skyline PRISM report exported as
parquet, not only a DIA-NN library. Nothing else is affected: the PRISM CSV path,
`.blib` and every part of mzML processing are pure managed.

## BiblioSpec (.blib)

A `.blib` stores the **observed** m/z of each reference peak. Used directly, matching against
it measures the difference between two runs' calibration errors rather than an absolute mass
error - which is not what MARS is for.

So for annotated peaks MARS recomputes b and y fragment m/z from the peptide sequence, using
the per-position mass deltas in the library's own `Modifications` table. That yields a real
theoretical value, modifications included.

> The Python implementation recomputes from the *stripped* sequence, discarding
> modifications, so every fragment of a modified peptide that spans the modified residue gets
> a theoretical m/z wrong by the modification mass.

With no `Modifications` table to read, MARS falls back to the mass deltas written into the
modified sequence itself - `M[+15.9949]` gives one, `M[Carbamidomethyl]` and `M(unimod:35)`
name a modification without saying what it weighs. Where an entry carries a modification MARS
cannot weigh, its recorded m/z is used as-is rather than recomputed, and the count of such
entries is reported. Recomputing from a sequence with a modification silently dropped does not
produce a missing answer, it produces a confident wrong one: the residue keeps its unmodified
mass and every fragment past that position is off by the delta.

**Peaks the library does not annotate are skipped by default.** There is no way to know which
fragment ion an unannotated peak is, so its only available m/z is the observed one. A library
with hundreds of unannotated peaks per spectrum would swamp the real fragments with rows
whose label is meaningless.

### Libraries with no annotations at all

A library with no annotations at all is not refused on sight. Whether it can be used depends
on what its peaks are, and MARS finds out by naming every peak from its m/z: each one is
compared against the b and y ions computed from the sequence and the `Modifications` table, at
charges up to the precursor's (at most 3), and named after the nearest ion within 2 ppm.

- **Theoretical m/z.** A peak that was computed rather than measured lands on its ion to well
  under a ppm. When at least 80% of the library's peaks are named this way, the library is
  read as if it had carried those annotations: named peaks are kept and their m/z recomputed
  as usual, and the rest are skipped. The log says how many were named.
- **Observed m/z.** A measured peak almost never lands within 2 ppm of its ion on the
  instruments that need calibrating, so a library of observed spectra falls far short and is
  refused, naming the alternatives. `example-data/Stellar-HeLa-GPF.blib` is such a library:
  its `RefSpectraPeakAnnotations` table is empty, only 0.02% of its peaks are named, and
  running the Python implementation against it yields 7.9M pseudo-matches from a single file
  and a model that reduces the spread by 2.2%.

The 80% threshold leaves room for ions MARS does not compute, such as neutral losses, and
nothing more: the two kinds of library are not close.

### Osprey results

[Osprey](https://github.com/maccoss/osprey) writes its search result as a `.blib` that can be
handed straight to `--library`:

```bash
mars calibrate --mzml-dir runs/ --library osprey.blib
```

Its peaks are fragment m/z copied from the search library, so for a predicted library (Carafe or
DIA-NN, say) they are theoretical, but it writes no peak annotations. That is the case the
section above handles. On a 21,340-precursor Stellar result all 333,198 peaks were named, the
worst of them 0.11 ppm from its ion.

A result searched against a library of *observed* spectra carries their observed m/z
instead, and is refused like any other.

### Elution windows

Each entry is matched only in spectra inside its elution window, taken from the first of
these the library has:

1. **Per-run boundaries** in the `RetentionTimes` table, from the source files that match the
   mzML being processed. Matched by name the same way as a PRISM report's `File Name`, and
   widened across every matching run. Osprey writes each run's integration boundaries here.
2. **The entry's own boundaries**, `startTime` and `endTime` in `RefSpectra`.
3. **A fixed window** of `--rt-window` either side of the entry's library RT (default
   0.083 min, five seconds).

BiblioSpec writes the first two for every library, but a library built from DDA searches
leaves the boundaries NULL or zero, and MARS uses them only where the end is after the start.
The log says how many entries took their window from each source. A PRISM report's elution
windows are still the best-supported source when available.

### No native SQLite

`.blib` is a SQLite database, but MARS reads it with a small managed reader written for this
purpose - B-tree walking, overflow page chains, record decoding - rather than
`Microsoft.Data.Sqlite`. That keeps this path free of per-platform native binaries, which is
a stated goal of the port.

The goal is not fully met today: `Parquet.Net`, used for DIA-NN libraries, brings a native
compression library with it. It is confined to `MARS.IO`, so `MARS.Core` remains pure
managed, but a build that reads DIA-NN parquet is not native-free. Splitting the DIA-NN
reader into its own assembly would restore the property for consumers that do not need it.

The reader is read-only and supports table B-trees, overflow chains, the record format and
UTF-8/UTF-16 text. It does not support indices, WAL or writing, none of which a library scan
needs.

## RF temperature logs (optional)

Up to four extra features become available when RF generator temperature traces are supplied:

```bash
mars calibrate ... --temperature-dir temperature_csvs/
```

Files are matched by name: `RFA1-`, `RFA2-`, `RFC1-` and `RFC2-{mzml base name}.csv`, exported
from Xcalibur as chromatogram CSVs. Lookups are nearest-neighbor in retention time. A sensor is
used only when every input file has its log; a model that uses any carries a fallback for runs
without them (see `mars apply` in [cli-reference.md](cli-reference.md)).

They contributed little on the reference cohort (importance below 0.01 each), so this is
worth having when the logs exist and not worth chasing when they do not.

## Choosing a tolerance

Usually you do not have to. MARS reads the mass analyzer out of the mzML and picks:

| Detected | Tolerance | QC report drawn in |
|---|---|---|
| Ion trap, quadrupole | 0.3 Th | Th |
| Orbitrap, FT-ICR, TOF, Astral | 10 ppm | ppm |

It says which in the log, on the line above the first match:

```
INFO   high-resolution data; fragment tolerance 10 ppm (--tolerance or --tolerance-ppm to override)
```

Override it with `--tolerance`, `--tolerance-ppm`, or `--resolution unit|hram` - see
[the CLI reference](cli-reference.md#resolution-and-tolerance).

**Why it matters more than it looks.** An absolute tolerance on high-resolution data is far
too wide: 0.3 Th is about 430 ppm at m/z 700, so the window is two orders of magnitude wider
than the error and the most-intense-peak rule routinely selects a different ion. A ppm
tolerance on ion-trap data is far too narrow to catch the error MARS exists to measure.
Neither mistake stops the run. Matching the Astral file below at 0.3 Th returns 3,414,802
fragments rather than 1,408,902, and reports a standard deviation of 162 ppm against the
4.1 ppm that is really there - a complete report, all of it meaningless. That failure being
silent is why the analyzer is detected rather than documented.

`mars qc` reports the error in both Th and ppm whichever scale it draws in, which is the
quickest way to check the tolerance is sane before training anything.
