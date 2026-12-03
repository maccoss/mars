# MARS vNEXT Release Notes

One-sentence summary of the release, written when there is something to summarise.

## New Features

- **The QC report's feature figures show the trend where the data is.** The "Error against
  each feature" panels were hard to read for most of the space-charge features: these are
  ion counts and ratios spanning several orders of magnitude, and on the 67 kDa Stellar runs
  80-94% of their fragments fell in the first 5 of 72 columns, leaving the rest of the
  figure to a sparse tail. Three changes:
  - Features that crowd into the low end of a linear axis are now drawn on a `log10` axis
    ticked at decades, and the rows that are exactly zero (no neighboring peak) are drawn as
    a separate column beside it, with a dot at their median error. The axis label says
    "(log scale)". m/z, the log intensities, time and injection time stay linear.
  - The density is colored on a square-root scale (it was a 0.4 power), and the before and
    after panels now share one scale, so the same color is the same number of fragments in
    both; each panel used to be scaled to its own peak. The color bar is in fragments per
    cell.
  - The median line breaks over columns with fewer than 100 fragments, where before it ran
    through any column of 20 or more, and is drawn with a dark casing so it reads over
    every part of the ramp.

  Only the HTML report changes; corrected mzML output is unaffected. The report's figures
  also no longer log an invalid-SVG-attribute error per figure in the browser console.

- **New QC report figures: error by input file, and instrument temperatures.** With more
  than one input file, the report draws each file's error as a box (median, middle half,
  10th-90th percentile), before and after correction, so a file with an offset of its own
  or a worse fit is visible rather than averaged away. With `--temperature-dir`, it draws
  each sensor's reading across the run, one line per file, captioned with how far the
  sensor moves within a run and between runs. Cross-validation by file labels each fold
  with the file it held out.

- **`--cv-by-file` cross-validates by input file.** Each fold holds out one whole run, so
  the expected-on-new-data figure is what a frozen model does to a run it has never seen,
  which is what `mars apply` does. The default peptide folds draw their held-out rows from
  the same runs, so anything that identifies a run helps them and would not help a new run.
  Needs at least two input files.

- **RFA1 and RFC1 temperatures.** `--temperature-dir` now also reads `RFA1-` and `RFC1-`
  CSVs beside `RFA2-` and `RFC2-`, as `rfa1_temp` and `rfc1_temp`. Across the Stellar
  runs surveyed, RFA1 moved by up to 3.5 C within a run and 4.1 C between runs, and RFC1 by
  7.6 C between runs, against 0.5 C and 2.2 C between runs for RFA2 and RFC2. A
  sensor is used only when every input file has a log for it; one missing from some files
  is named in a warning and left out, rather than fed to the model as a temperature no run
  had. **Changes written output:** a `--temperature-dir` that holds `RFA1-` or `RFC1-` CSVs
  for every run now adds those features to a new model, so its corrected mzML differs from
  the same command on the previous release.

- **Models that use temperatures carry a fallback.** `calibrate` also fits the model
  without the temperature features and saves it in the model file. `mars apply` corrects
  a run that has no log for a sensor the model uses with the fallback, where it used to
  substitute 0 C - a temperature no training spectrum had. **Changes written output:** a
  run `apply` corrects with the fallback gets different corrected mzML from before. Model
  files without a fallback load and behave as before.

## Bug Fixes

## Performance

## Breaking Changes

- **Temperatures are used only for ion trap MS2.** The `RFA`/`RFC` sensors belong to the
  linear ion trap, so `calibrate` and `qc` now ignore `--temperature-dir`, with a warning,
  when any input file records its MS2 spectra in an Orbitrap or Astral analyzer, and
  `mars apply` corrects such a file with the model's fallback. A model file saved without a
  fallback still reads its logs, as it did when it was trained. Those analyzers are
  temperature-regulated, and their own sensors did not help either: on leave-one-file-out
  cross-validation, Orbitrap Fusion Lumos MS2 (four runs) gave a 7.8% error reduction with
  its Orbitrap temperatures against 8.4% without, and Orbitrap Astral Zoom (four runs) 4.4%
  with its detector, ambient and PCB temperatures against 4.2%. **Changes written output:**
  Orbitrap or Astral data calibrated with `--temperature-dir` now gets a model without the
  temperature features, and `apply` of a temperature model with a fallback to such a file
  now uses the fallback, so the corrected mzML differs from the previous release in both
  cases.

- **Acquisition time is no longer a model feature.** The time a spectrum was acquired,
  counted from the first run, identifies the run rather than describing the instrument, so
  it cannot carry over to a run acquired later: a frozen model applied to new data meets
  acquisition times it never saw. Leave-one-file-out cross-validation on six Stellar runs
  gave the same expected error with and without it (MAD 0.0820 Th both). There is no option
  to turn it back on. New models have one feature fewer, so corrected mzML from `calibrate`
  changes slightly; existing model files that use the feature still load and apply as
  before.
