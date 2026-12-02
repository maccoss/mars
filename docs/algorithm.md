# The MARS recalibration algorithm

How MARS turns a spectral library and a set of DIA runs into corrected m/z values.

- [The problem](#the-problem)
- [Overview](#overview)
- [Step 1: Fragment matching](#step-1-fragment-matching)
- [Step 2: Feature extraction](#step-2-feature-extraction)
- [Step 3: Model training](#step-3-model-training)
- [Step 4: Correction](#step-4-correction)
- [What the model actually learns](#what-the-model-actually-learns)
- [Determinism](#determinism)
- [Limits](#limits)

## The problem

A mass analyzer's reported m/z drifts. On a Thermo Stellar ion trap the drift is large
enough to matter: across a five-file HeLa GPF-DIA cohort the fragment mass error has a
standard deviation of **0.118 Th** and a median absolute deviation of **0.080 Th**, with
a systematic offset of about -0.013 Th.

That error is not random. It varies with where the peak sits in the scan, how much signal
the trap accumulated, how crowded the neighborhood is, and when in the run the scan
happened. Anything systematic is learnable, and anything learnable can be subtracted.

MARS learns the systematic part from peaks whose true m/z is already known - fragments of
peptides a spectral library has identified - and applies the learned correction to every
peak in the file.

## Overview

```
                spectral library                     mzML (MS2)
                       |                                  |
                       +--------------+-------------------+
                                      |
                            [1] fragment matching
                     most intense peak within tolerance
                                      |
                        delta_mz = observed - theoretical
                                      |
                            [2] feature extraction
                        22 features per matched peak
                                      |
                            [3] model training
                    gradient boosted trees, squared error
                                      |
                                 model.json
                                      |
                            [4] correction
                    corrected = observed - predicted error
                                      |
                              {input}-mars.mzML
```

MARS makes **two passes** over each file. The first reads spectra, matches fragments and
builds training rows. The second re-reads the file and splices corrected m/z arrays into a
byte-for-byte copy of the original. Neither pass holds the file in memory; a 4.9 GB Astral
run streams in the same working set as a 1.2 GB Stellar one.

## Step 1: Fragment matching

A library fragment is compared against a spectrum only when the spectrum could plausibly
contain it:

1. **Isolation window.** The library precursor m/z must fall inside the spectrum's DIA
   isolation window, `low <= precursor_mz <= high`, both bounds inclusive.
2. **Retention time.** The spectrum's scan start time must fall inside the library entry's
   RT window, `rt_start <= rt <= rt_end`, both inclusive. Entries with no RT window are
   considered at every retention time.

Within a candidate spectrum, each fragment is looked for within a tolerance of its
theoretical m/z - either absolute (`--tolerance`, default 0.3 Th) or relative
(`--tolerance-ppm`, appropriate for Orbitrap and Astral data).

> **MARS takes the MOST INTENSE peak in the window, not the nearest.**
>
> This is the single most important choice in the matching step. Taking the nearest peak
> would bias every label toward zero - you would be selecting for peaks that agree with
> the library and measuring the error you had already assumed. The most intense peak has
> the best-determined centroid, and whatever error it carries is the error worth learning.

Peaks below `--min-intensity` (default 500) cannot become training rows. The threshold
governs training only; **every** peak in a corrected spectrum is corrected regardless of
intensity.

The label is:

```
delta_mz = observed_mz - theoretical_mz
```

Positive means the instrument reported the peak too high. There is no q-value filter and
no outlier trimming: confidence comes from the library having been built from confident
identifications, and the tolerance bounds the label by construction.

### Anchoring the window on the monoisotopic peak

Everything above assumes the window is over the peak. That holds while the instrument's
error is small against the window, and stops holding before the error reaches the window
width - because what replaces the monoisotopic peak inside the window is not nothing.

A fragment's isotopes sit `1.00335 / z` Th apart, that being the 13C-12C mass difference
divided by the charge the matcher works in. So for an offset `d`, an isotope enters a
`+/-T` window when `|d + 1.00335/z| <= T`. At the default 0.3 Th that is:

| Fragment charge | Isotope spacing | Offsets that admit the M+1 |
|---|---|---|
| 1+ | 1.0034 Th | -1.30 to -0.70 Th |
| 2+ | 0.5017 Th | -0.80 to -0.20 Th |
| 3+ | 0.3345 Th | -0.63 to -0.03 Th |

The multiply charged fragments are the near case, and they are not rare: the Stellar
reference library is 38% doubly and 16% triply charged products. A -0.25 Th offset - well
inside what MARS was built to correct - already sends 18.5% of the 2+ matches to the M+1.

An isotope match is the dangerous kind of wrong. Its residual is every bit as tight as a
real match's, so the model trains on it happily, every accuracy figure in the QC report
stays good, and the correction is a whole isotope spacing out. On the reference run with
the library shifted to simulate a -0.75 Th offset, matching unanchored found 58,412
fragments, none of them monoisotopic and 66% of them the M+1, and reported a 32.7%
reduction in MAD while learning a +0.15 Th correction where the truth was -0.75.

So before matching a run, MARS finds the coarse offset and centres the window there:

0. **Sample.** Spectra are read from the head of the run until 20,000 fragment targets
   have been collected, a target being one library fragment in one spectrum with a peak
   near it. That is sound only while the RT windows keep out every peptide that has not
   eluted yet, so where any library entry has an RT window, entries without one are left
   out of the sample, and spectra before the earliest window are passed over. Without
   this, an unwindowed entry - a DIA-NN decoy, for instance - is tried in every spectrum,
   and before anything elutes it is the only thing that yields targets: on a three-run
   Stellar cohort the whole sample came from the first 0.3 to 1.2 minutes, before the
   earliest library peptide at 1.6, and the scan answered -0.37, -1.21 and -1.18 Th for
   replicates that DIA-NN put within 0.1 Th.
1. **Shift scan.** Over a 0.01 Th grid spanning +/-1.3 Th, the shift that puts the most
   library fragments within 0.15 Th of a peak. Ties go to the middle of the longest run of
   tied shifts, and so downwards - the M+1 is always the higher of a tied pair, so the
   lower candidate is the monoisotope.
2. **Monoisotopic check.** While most singly charged fragments that hit at the shift show a
   *larger* peak one isotope spacing below it, the shift steps down by that spacing. The
   test is on intensity rather than presence because a fragment's M+0 outweighs its M+1
   over most of the mass range, and on "most" rather than "all" because above roughly
   1500 Da it stops doing so. Doubly charged fragments vote only when there are too few
   singly charged ones: a unit-resolution trap often does not separate 0.5 Th spacing.
3. **Refinement.** The median offset of the peaks the scan found, which answers past the
   grid's resolution and past the flat top that a hit tolerance wider than the error
   creates.
4. **Contrast.** The scan always has a maximum, so the count at the answer is compared
   with the count one 13C spacing below it. Nothing of the fragment sits there - there is
   no M-1 - so that count is the background unrelated peaks produce. A fragment population
   clears it easily; the highest point of noise does not, because unrelated peptide peaks
   fall on the same nominal-mass lattice at every whole-Th offset. Below 1.5 times the
   background the anchor reports no clear offset and the run is matched unshifted, with a
   warning. It is checked after the step-down, so an answer that began on the M+1 is
   judged from the M+0 it stepped to; the sample reaches a further isotope spacing below
   the scan range so the count is there to compare against.
5. **Gate.** The shift is applied only when it exceeds half the matching tolerance.
   Below that the monoisotopic peak is already inside the window, and shifting would move
   the window for no gain on every well-calibrated run.

The shift moves the window, the neighbour-intensity sums and the `fragment_mz` feature -
everything that describes *where a peak sits*. It does **not** move the label, which stays
`observed_mz - theoretical_mz`, the whole error. So the offset travels inside the trained
model and [Step 4](#step-4-correction) needs to know nothing about it. The model still
learns whatever m/z dependence the offset has, exactly as before; the anchor supplies only
what the model cannot, because the model never sees a peak the matcher did not hand it.

This runs for absolute tolerances only. Automatic anchoring is not supported for a ppm
window, and that leaves one case MARS does not catch.

A ppm window is far narrower than any isotope spacing - 10 ppm at m/z 500 is +/-0.005 Th,
against 0.33 Th between a 3+ fragment's isotopes - so an offset that grows gradually loses
the monoisotope long before an isotope comes near, and costs the matches outright. The
exception is an offset that sits almost exactly a whole isotope spacing below the library
m/z. At -1.00335/z Th the M+1 of a z+ fragment lands on the library m/z, inside even the
narrowest window, while its monoisotope sits outside: at 10 ppm and m/z 500, an offset
within 0.005 Th of -0.502 Th does this to every 2+ fragment. At -1.003 Th it happens to
every charge at once - the M+1 of a 1+ fragment, the M+2 of a 2+, the M+3 of a 3+.

Those matches are as tight and as centred as real ones, so the placement check below can
pass them and the accuracy figures look normal. A run in this state may give itself away by
matching far fewer fragments than it should, or by matching mostly one fragment charge, but
MARS checks neither. If a ppm run's offset could plausibly be near a whole isotope spacing,
set it by hand with `--mz-shift`, which works with `--tolerance-ppm`.

Each run in a cohort is anchored separately, because the window has to go where that run's
peaks are. One model is still trained for the whole cohort, and nothing in it says which
run a row came from, so MARS warns when the runs needed shifts spanning more than half a
tolerance.

`--mz-shift <Th>` matches at a stated offset instead of looking for one; `--no-anchor`
turns the step off.

### Checking that the window was in the right place

The anchor can fail - on a run too sparse to sample, or an offset past where it looks - so
the shape of the matched errors is checked afterwards, per run, against what a real
fragment population looks like. Two statistics do it, and neither needs a reference run, an
instrument model or a tolerance assumption:

- **Mode offset.** How far the densest 5% of the window sits from the window's centre, as
  a fraction of the half-window.
- **Edge density.** Density in the outermost bin, as a fraction of the mode's. A real
  population dies away well before the window edge; one whose true centre is outside is
  still climbing when it gets there.

Both are flagged above 0.4. On the reference cohort as acquired they read 0.08 and 0.13.
With the library shifted to simulate instrument offsets of -0.25, -0.50 and -0.75 Th they
read 0.78/0.83, 0.98/1.00 and 0.83/0.94 - so the thresholds sit a factor of three clear of
a healthy run and a factor of two below the mildest failure. After anchoring, all three
shifted runs read 0.08 and 0.13 - the unshifted run's own numbers.

Peakedness - how far the mode stands above a flat distribution - was measured and
discarded. It reads 2.13 on both the healthy run and the worst failure, because a
distribution piling up against a window edge has a mode too. Unique precursors matched is
likewise no use: it moved from 3,021 to 2,984 between a healthy run and one matching
nothing but noise and isotopes, because a 0.3 Th window finds *something* for almost every
precursor.

## Step 2: Feature extraction

Each matched fragment becomes one row of up to 22 features. The order below is the model's
feature order and is part of the on-disk model contract.

**Where the peak is, and how strong**

| Feature | Meaning |
|---|---|
| `precursor_mz` | Isolation window target m/z. Different DIA windows can calibrate differently. |
| `fragment_mz` | The reference m/z. Mass error is mass-dependent, so this is the backbone of the model. |
| `log_intensity` | log10 of peak intensity. A weak peak has a noisier centroid. |
| `log_tic` | log10 of the spectrum's summed intensity. A proxy for total trap loading. |

**How much charge was in the trap**

| Feature | Meaning |
|---|---|
| `injection_time` | Ion injection time, in seconds. |
| `tic_injection_time` | Summed intensity x injection time: total ions rather than an ion rate. |
| `fragment_ions` | Peak intensity x injection time: this peak's ion count. |

**What was next to the peak** (the space-charge features)

Six windows of summed neighbor intensity, each 1 Th wide, scaled by injection time:

| Feature | Window, relative to the reference m/z x |
|---|---|
| `ions_above_0_1` | (x + 0.5, x + 1.5] |
| `ions_above_1_2` | (x + 1.5, x + 2.5] |
| `ions_above_2_3` | (x + 2.5, x + 3.5] |
| `ions_below_0_1` | (x - 1.5, x - 0.5] |
| `ions_below_1_2` | (x - 2.5, x - 1.5] |
| `ions_below_2_3` | (x - 3.5, x - 2.5] |

Plus six ratio features, `ions_* / fragment_ions`, expressing the neighborhood relative to
the peak itself rather than in absolute terms.

The half-Th offsets are deliberate: isotopes sit at +1, +2, +3 Th, so a window running from
+0.5 to +1.5 brackets the first isotope instead of straddling two. Bounds are exclusive at
the low end and inclusive at the high end. A window that runs past the edge of the recorded
scan range simply finds nothing and sums to zero - there is no missing-value marker.

**When, and how hot**

| Feature | Meaning |
|---|---|
| `absolute_time` | Seconds since the earliest acquisition in the cohort. **Off unless `--acquisition-time` is passed** (see below). |
| `rfa1_temp`, `rfa2_temp`, `rfc1_temp`, `rfc2_temp` | RF generator temperatures at that retention time, when temperature logs are supplied for every input file. A model that uses any of them also carries a fallback fitted without them, for runs whose logs are missing. |

Acquisition time was a default feature until the release after 26.5.1. It is now opt-in. A
model applied to a run acquired after training has never seen that run's time, so the trees
treat it as later than anything they learned from and apply whatever correction the last
training run needed. And across several runs the clock identifies the run, which lets the
model learn a separate offset per run: it fits the training cohort and carries nothing over
to the next one. Cross-validation split by peptide cannot see this, because every run is in
every fold's training data; `--cv-by-file`, which holds out whole runs, can. The physical
causes of drift - temperature, ion population - transfer to a new run in a way the clock does
not.

### Features are selected, not assumed

Not every run supports every feature, and two different things can be missing.

**No injection time at all.** A file with no `MS:1000927 ion injection time` cvParam loses
fifteen of the twenty-two at once - `injection_time`, `tic_injection_time`, `fragment_ions`,
the six neighbor windows and the six ratios. All of them count ions, and without an injection
time there is nothing to turn an ion rate into an ion count with. Bruker and Sciex files
tested here are in this position.

**An injection time that never moves.** Only `injection_time` and `tic_injection_time` go: a
constant cannot be split on, and TIC times a constant is `log_tic` rescaled. The other
thirteen stay. They are scaled by the injection time but are not it, and multiplying a column
by a positive constant does not reorder it, so every split a tree could have made on them is
still available.

Whether it moves is decided from the whole matched column, not from a sample of the head of
the run. An ion trap holds its injection time at the method's ceiling until the trap actually
fills, which on a gradient is the entire void volume - so a run judged on its first few hundred
spectra reads as constant no matter what it does later. Every Stellar run tested does exactly
that, one of them with two thirds of its spectra off the ceiling.

The fitted model records the names it actually used, and loading a model whose feature list
does not match the extractor is a hard error rather than a warning.

**No feature is ever NaN.** Rows that cannot supply a selected feature are dropped before
training. This is a hard requirement, not tidiness: the tree implementation maps NaN to the
lowest bin while the tree walk sends it right, so a NaN reaching the model would be routed
inconsistently between fitting and scoring.

## Step 3: Model training

Gradient boosted trees with a squared-error objective, from
[`Osprey.ML`](https://github.com/ProteoWizard/pwiz/tree/master/pwiz_tools/Osprey/Osprey.ML) -
the same implementation Osprey uses for FDR scoring, so there is one boosting implementation
to maintain rather than one per tool.

| Hyperparameter | Value |
|---|---|
| objective | squared error |
| boosting rounds | 100 |
| max depth | 6 |
| learning rate | 0.1 |
| min child weight | 1.0 |
| subsample / colsample | 1.0 / 1.0 |
| L2 (lambda) / L1 (alpha) | 1.0 / 0.0 |
| histogram bins | 256 (clamped to 255) |
| seed | 42 |

Rows are weighted by observed peak intensity, normalized to mean 1. The normalization
matters: under squared error the hessian **is** the sample weight, so raw detector counts
would put the summed hessian in the millions and make `min_child_weight` meaningless.

By default MARS trains five models, one per fold, with **folds split by peptide**, and
every reported number comes from a model that never saw the peptide it is scoring. A
peptide's fragments recur across hundreds of spectra with the same theoretical m/z, and
`fragment_mz` is a feature, so splitting rows rather than peptides would let the model
memorize a peptide's error and report an accuracy it cannot reach on anything new. See
[model.md](model.md#cross-validation).

> **A note on `min_child_weight`.** It thresholds the summed hessian, and the hessian means
> different things under different objectives. Under logistic loss it is p(1-p), never above
> 0.25, so a threshold of 1.0 means several samples. Under squared error it is the weight,
> so with unit weights 1.0 means exactly **one** sample. Hyperparameters do not transfer
> between objectives.

Below `--min-training-rows` (default 1000) MARS refuses to fit and exits 2, rather than
producing a model built on noise.

[model.md](model.md) goes further: why boosted trees rather than a polynomial, how the
objective and histogram splits work, how the model file is laid out, and how the
predictions compare against Python's XGBoost on identical rows.

## Step 4: Correction

For every peak of every qualifying MS2 spectrum:

```
corrected_mz = observed_mz - model.PredictDelta(features)
```

The sign follows from the label: `delta_mz` is observed minus theoretical, so the predicted
error is subtracted. Getting this backwards roughly doubles the error instead of halving it,
which is at least a loud failure.

Two differences from training are worth knowing:

- **`fragment_mz` is the observed m/z**, because at correction time there is no library to
  supply a theoretical one. The two differ by at most the matching tolerance.
- **The neighbor windows are anchored on each observed peak**, for the same reason.

MS1 spectra, intensity arrays, chromatograms and all metadata are untouched. Spectra whose
isolation window is wider than `--max-isolation-window` are skipped entirely.

### Keeping m/z ascending

A per-peak correction can in principle reorder two adjacent peaks, and mzML consumers assume
a sorted m/z array. `--on-reorder` chooses what happens:

| Mode | Behavior |
|---|---|
| `clamp` (default) | Raise the offending peak to the next representable double above its predecessor. |
| `revert` | Leave that whole spectrum uncorrected. |
| `allow` | Write the values as they came out. For diagnosing how often it happens. |

Violations are counted and reported under every mode. On the reference Stellar cohort the
count is **zero** across 565,498 corrected spectra - corrections are two orders of magnitude
smaller than typical peak spacing, so this is a guard against a pathological model rather
than a routine event.

## What the model actually learns

Feature importance from the reference Stellar cohort, as reported by the Python
implementation's gain importance:

| Feature | Importance |
|---|---|
| `ions_above_0_1` | 0.346 |
| `adjacent_ratio_0_1` | 0.292 |
| `fragment_mz` | 0.156 |
| everything else | < 0.02 each |

Two thirds of the model is the **first neighbor window above the peak** and its ratio to the
peak's own intensity. That is a space-charge effect: an ion cloud sitting roughly one Th
above a peak perturbs the measured m/z of that peak, and the size of the perturbation scales
with how much charge is there relative to the peak itself. The mass-dependence term
(`fragment_mz`) comes third.

This is why the six neighbor windows exist at all, and why the injection-time scaling
matters: what perturbs the measurement is the number of ions, not the rate at which they
arrived.

### Results

Measured on the corrected files, by rematching the library against the written output:

| Stellar HeLa GPF-DIA, 5 files | Uncorrected | Corrected |
|---|---|---|
| Fragments matched | 352,349 | 358,334 |
| Mean delta m/z | -0.0134 Th | -0.0023 Th |
| Median delta m/z | -0.0082 Th | -0.0025 Th |
| Std delta m/z | 0.1180 Th | 0.0872 Th |
| MAD delta m/z | 0.0800 Th | 0.0464 Th |
| RMS delta m/z | 0.1188 Th | 0.0872 Th |

A 42% reduction in MAD and a 26% reduction in standard deviation.

Twenty features are used on this cohort. Most of the gain comes from the thirteen
ion-population features - `ions_above_0_1` alone carries the highest permutation importance of
any feature in the model. See the note on them and on injection time under
[the CLI reference](cli-reference.md); the release notes record what switching them off costs,
which is most of the correction.

**MARS does not help every instrument.** On an Astral plate the same pipeline moves the
spread by under 2%, because the data arrives already calibrated to about 4 ppm and there is
essentially nothing systematic left to remove. That is a real result about the data, not a
failure of the method: run `mars qc` first and see whether there is anything to correct
before correcting it.

## Determinism

MARS writes m/z values into files that get reprocessed and compared, so determinism is a
correctness requirement rather than a nicety.

**Identical input produces identical decoded m/z values** - on any thread count, on any
platform, on every run. The guarantees behind that:

- Histogram accumulation parallelizes **across features only**. One thread owns one
  feature's histogram and walks the node's rows in ascending order, so no summation order
  can depend on the thread count.
- Subsampling draws from a seeded `XorShift64`, never `System.Random`, whose seeded stream
  is a runtime implementation detail.
- Split selection walks features and bins in ascending order and takes a new best only on a
  strict improvement, so ties resolve to the lowest (feature, bin).
- Row partitioning is stable.
- Inference has no cross-row accumulation, so parallelizing it cannot change a value.

**File bytes are a different matter.** Compressed bytes are *not* guaranteed identical
across platforms, because the zlib each runtime ships is not the same. Verified on the same
input:

| | Windows | Linux |
|---|---|---|
| Output size | 1,176,380 bytes | 1,176,172 bytes |
| Raw bytes | differ | |
| Decoded m/z and intensity | **identical**, 0 of 10,283 peaks differ | |

Equivalence is defined on decoded values, which is what any consumer actually reads. Use
`mars compare a.mzML b.mzML` to check two files on that basis rather than with `cmp`.

## Limits

- **Centroided input is assumed.** Neither implementation currently detects or rejects
  profile-mode spectra.
- **MS2 only.** MS1 peaks are never corrected.
- **One model per invocation**, fitted across all input files together. With
  `--acquisition-time`, that is what makes `absolute_time` meaningful: it spans the cohort,
  so the model can learn drift across a run sequence - but only that sequence.
- **The correction is only as good as the library.** A library whose fragment m/z values
  are observed rather than theoretical teaches the model to reproduce another run's
  calibration error. See [spectral-libraries.md](spectral-libraries.md).

## See also

- [model.md](model.md) - the gradient boosted trees in depth, and the model file format
- [spectral-libraries.md](spectral-libraries.md) - the four library sources and their quirks
- [qc-report.md](qc-report.md) - how to read the figures MARS writes
- [mzml-passthrough.md](mzml-passthrough.md) - how the output file is written
- [cli-reference.md](cli-reference.md) - every command and option
- [architecture.md](architecture.md) - a map of the code
- [python-parity.md](python-parity.md) - how this is checked against the Python implementation
- [dotnet-port-spec.md](dotnet-port-spec.md) - the port specification and acceptance gates
