# Reading the QC report

Both `mars qc` and `mars calibrate` write two reports:

- **`mars_qc_summary.txt`** - the numbers, for a pipeline or a quick look.
- **`mars_qc_report.html`** - the same numbers plus the figures, as one self-contained file.

Mass error is expressed in **Th on unit-resolution data and ppm on high-resolution data**,
following whichever analyzer MARS read out of the mzML. Both scales appear in the summary
tables regardless; see [Th and ppm](#th-and-ppm).

`qc` runs before any model exists, so its report shows the error **as measured** and how it
varies with each feature. `calibrate` shows the same figures with an after-correction
overlay, plus an after-heatmap, feature importance and cross-validation. Everything below applies to both;
where they differ it says so.

The HTML file has no scripts, no external references, and fetches nothing when opened.
Everything is embedded, so it can be attached to an email and read by someone who has
neither the data nor the tool. A 22-feature report is around 550 KB.

`--no-html-report` skips it; `--html-report <path>` moves it.

## Th and ppm

Every summary figure is reported on both scales, side by side:

```
  Mean delta:     -0.0005 Th      -0.85 ppm
  Median delta:   -0.0009 Th      -1.53 ppm
  Std delta:       0.0029 Th       4.62 ppm
  MAD delta:       0.0014 Th       2.27 ppm
  RMS delta:       0.0029 Th       4.68 ppm
  MAE delta:       0.0022 Th       3.55 ppm
```

Both, because neither one is sufficient on its own. A trap is specified in Th and its error
really is roughly constant in Th, so Th is the scale on which its performance is flat and
comparable across the m/z range. A high-resolution analyzer is specified in ppm and its
error is roughly constant in ppm, so on that instrument a Th figure is the one that drifts
with m/z and cannot be compared to the vendor number. Reporting only one scale makes MARS
look either wrong or arbitrary depending on which instrument wrote the file.

The conversion is **per row, from each fragment's own m/z**, and then summarized - not the
aggregate Th figure divided by some nominal mass. The distinction is not cosmetic: fragments
in a plasma digest span most of a factor of four in m/z, so the shortcut would be off by
about that factor at the ends of the range. It also means the ppm and Th columns are not
rescalings of one another. Each is a summary of a different per-row quantity, and the ratio
between them varies with the m/z distribution of whatever matched.

Which one to read is a property of the instrument, not of the report. On the Stellar data
below the interesting numbers are hundredths of a Th; on Astral data they are single-digit
ppm.

## Matching window

Before the accuracy figures, one line per run saying where its matching window ended up and
how the matched errors sat inside it:

```
Matching window:
  Ste-2024-12-02_HeLa_600-700_16.mzML: centred on the library m/z; mode +0.023 Th from the
  window centre (8 % of the half-window), edge density 13 % of the mode's
```

On a ppm window the mode is reported in ppm, because a ppm window is a different width in Th
at every m/z: each row is converted to its own error in ppm and judged against the one window
those then share. The HTML report carries the same block, above the verdict, and turns it
amber when any run is suspect.

`centred at -0.757 Th (m/z anchor)` instead of `centred on the library m/z` means MARS found
a coarse offset in this run and moved the window onto it. That is reported rather than
warned about: the offset is a fact about the instrument, and finding it is what lets the rest
of the report be measured against the real fragment peaks.

The two percentages say whether the window was over the peaks at all. A real fragment
population has a mode near the window centre and almost nothing at the edges; both numbers
run well under 20%. When either passes 40% the report carries a warning, and **everything
below it should be treated as unreliable** - not because the numbers are bad, but because
they will not be. A window that has drifted off the monoisotopic peak onto an isotope of it
produces residuals as tight as a correct match, so the MAD, the reduction and the
cross-validation all look normal while the correction is a whole isotope spacing wrong.

That is the one failure in this report that the accuracy figures cannot show you, which is
why it is printed above them. See
[the algorithm doc](algorithm.md#checking-that-the-window-was-in-the-right-place) for where
the thresholds come from.

## The verdict line

At the top, before any figure. After `calibrate`:

> **46.2% reduction** in median absolute deviation, 0.0802 → 0.0432 Th. The correction removed
> a substantial part of the mass error.

After `qc`, where there is no model to report on:

> **0.0802 Th** median absolute deviation across 146,515 matched fragments, with a median of
> -0.0042 Th. The median is close to zero, so there is no large constant offset. Whether the
> spread is systematic enough to remove is what fitting a model would show.

The `qc` line deliberately stops short of predicting how much is removable, because nothing
short of fitting a model answers that. What it can say is how much of the error is a plain
constant offset - a median far from zero - which is the most straightforwardly correctable
thing there is.

Median absolute deviation rather than standard deviation, because a handful of badly
matched peaks move a standard deviation and should not be allowed to decide whether the run
worked.

**A small number here is a legitimate result, not a failure.** On an already
well-calibrated instrument there is little systematic error to remove, and the report says
so rather than implying something went wrong. If it reports that essentially nothing was
removed, the correct response is usually to keep the original files.

## Mass error distribution

The uncorrected error against what is left after correction, overlaid. After `qc` there is
only the one distribution: the error as measured.

This is the headline figure and it is close to sufficient on its own. If the two
distributions are not visibly different, nothing further in the report matters.

What to look for:

- **A narrower after-distribution.** That is the whole point.
- **A shift toward zero.** The before-distribution is often offset - a systematic bias
  across the whole run - and correcting that alone is worth a lot.
- **A remaining spread that is roughly symmetric.** What is left should look like noise. A
  residual distribution that is still lopsided means there is structure the model did not
  capture.

The axis is bounded at a high percentile of the uncorrected error, so a few extreme rows
cannot squash the informative part into a sliver.

## Error across retention time and fragment m/z

Two panels after `calibrate`, before and after; one after `qc`. Color is the **median**
error in each cell - median, not mean, because a few mismatched peaks in a sparse cell
would otherwise invent structure that is not there.

This is the most useful figure in a `qc` report. Visible structure means the error is
systematic, and systematic error is the kind MARS can remove; a featureless panel means it
is mostly noise, and calibrating will not achieve much.

This is the figure that tells you the error is *systematic* rather than random, and
therefore correctable at all:

- **Visible structure in the before panel** - bands, gradients, blocks - is systematic error.
  That is what MARS removes.
- **A washed-out after panel** is the goal. Color surviving in the same places means the
  model did not capture that region.
- **Structure along the m/z axis alone** is the classic mass-axis miscalibration.
- **Structure along the time axis** is drift during acquisition.
- **Blocky vertical bands** usually track the GPF or DIA isolation scheme rather than
  anything physical, since each precursor window contributes a distinct set of fragments.

Empty cells are simply where no fragment matched.

## Error by input file

*Shown when there is more than one input file.*

One row per file: the bar is the median error, the box the middle half of the fragments, the
whiskers the 10th to 90th percentile, with the number of matches on the right. `calibrate`
draws each file before (red) and after (blue) correction; `qc` draws the error as measured.

The pooled figures average over the files, and a file that sits apart disappears into that
average. Read it for:

- **Boxes at different offsets before correction** - each file needs correcting differently.
  A model can only learn that if one of its features tells the files apart, and a feature
  that does so only by naming the run, such as acquisition time, will not carry over to a
  new run.
- **A box still off zero, or wider than the rest, after correction** - a file the model fits
  worse than the others. These are the files the model was fitted to, so this is the
  optimistic view; `--cv-by-file` scores each file with a model that never saw it.

## Cross-validation

*`calibrate` only.*

Per-fold accuracy, the pooled out-of-fold figure, and the spread across folds. By default the
folds are split by peptide, so every row was scored by a model that never saw its peptide.

With `--cv-by-file` there is one fold per input file instead, labelled with the file it held
out, and every row was scored by a model fitted to the other files only. That is the honest
estimate for `mars apply` on a new run: peptide folds still draw their held-out rows from the
same runs, so anything that tells the runs apart - a run's own offset, its acquisition time -
helps a peptide fold and is of no use on a run the model has not seen. When the two disagree,
the by-file figure is the one to believe for reuse.

Read the **spread** row, and the two figures below the table that plot it. One held-out
number tells you how the model did on one split; five tell you whether that number was
luck.

Each figure places every fold's value on an axis, marks the pooled figure, and shades one
standard deviation either side of the fold mean:

- **Folds clustered together** - the estimate is stable, and the pooled number can be quoted
  as-is. On the reference Stellar run the five folds span 0.0440 to 0.0452 Th, a standard
  deviation of 0.0004 Th against a corrected error of 0.0446 Th, so which peptides happened
  to land in which fold barely matters.
- **Folds scattered across the band** - the cohort contains regions the model handles very
  differently, and the pooled figure is an average over them rather than a description of
  any of them. Worth finding out what separates the good folds from the bad before trusting
  the correction.
- **One fold well away from the rest** - usually a peptide population that behaves
  differently: a different charge state, a different elution region, a contaminant set.

Two metrics are plotted: median absolute deviation of the residual, which is the accuracy,
and Pearson r, which is how much of the error's structure the model tracks. They can
disagree, and it is informative when they do - a fold with a good MAD but a poor r is one where there was little
error to find rather than one the model handled well.

Then read the **gap**: the difference between what the correction leaves on the data it was
fitted to and what it leaves on peptides it never saw.

This is not a measure of cheating. The correction model is fitted to all the data on
purpose - calibrating a run from species identified within it is what mass calibration is -
and the correction moves a peak onto a fitted surface rather than onto its theoretical m/z,
so there is little scope to memorize individual peaks. What a large gap does say is that the
surface is being driven by the particular peptides in this run rather than by the
instrument: the fit is thin, and `mars apply` would disappoint on other files.

Both numbers appear at the top of the report:

- **After Calibration (these files, corrected)** - what the corrected output will look like
  when re-matched. This is the one to quote for the run in hand.
- **Expected on data not used to fit** - what the same procedure achieves on a run it was
  not fitted to. This is the one to quote for `mars apply`.

## Feature importance

*`calibrate` only - there is no model to interrogate after `qc`.*

Permutation importance: how much the validation error degrades when one feature's values
are shuffled, normalized to sum to 1.

Split counts are not used, because a feature with many distinct values accumulates splits by
offering more places to cut whether or not those cuts help. Permutation importance measures
what the model would actually lose.

A feature near zero is carrying no weight. On the reference Stellar cohort the two RF
temperature features score below 0.01 each - which is why the advice is that temperature
logs are worth using when you have them and not worth chasing when you do not.

## Instrument temperatures

*Shown when the runs' RF temperatures were read: from a `.raw` file's status log, or for mzML
from `--temperature-dir`.*

One figure per sensor that had a log for at least one file: the reading across the run, one
line per file, colored by input order from dark to light, so a drift across a batch shows as
a gradient. The caption gives two numbers - the largest range within any one run, and how far
the per-run median moves between runs (both between the 1st and 99th percentile, so a single
glitched reading does not set them) - and how many files had a log.

Those two numbers are what a temperature can offer the model. Movement within a run can follow
drift along the gradient. Movement between runs can only tell the runs apart, which helps a new
run only if its temperature falls inside the range seen here. A sensor that moves by a few
tenths of a degree carries nothing either way. Every sensor that was loaded is drawn, including
one left out of the model because some file had no log for it.

## Error against each feature

One figure per active feature, before and after correction side by side. Each panel is a
density of mass error against the feature, colored on the viridis ramp from dark purple to
yellow, with empty cells left white, and the line over it is the **median error per
column**.

The color is the number of fragments in a cell, on a **square-root scale over the whole
panel**, read off the bar to the right in fragments per cell. Both panels share that scale
and one vertical range, because the after panel being visibly tighter is the result. The
square root lifts the sparse cells enough to show the shape of the cloud without letting
them compete with its core: on a linear scale only the core shows, and on a log scale the
sparse tail looks as substantial as the core. Scaling each column to its own busiest cell
was tried and dropped: it showed where the error sat within a column, but drew a thin column
as brightly as a full one and hid where the fragments actually were.

The median line breaks over any column with fewer than 100 fragments, where a median would
be noise. It is cased, a dark stroke under a white one, so it reads over both the white of an
empty cell and the bright core of the cloud.

**Log axes.** Most of the space-charge features are ion counts or ratios of them. They span
several orders of magnitude with a long, thin upper tail, so on a linear axis nearly every
fragment lands in the first few columns: on the reference Stellar runs, 80-94% of the
fragments of these features fell in the first 5 of 72 columns. A feature is drawn on a log
axis when it is non-negative and 90% of its fragments sit in the lowest 30% of a linear
one; the axis label then says "(log scale)", and the axis is `log10` of the positive values,
ticked at decades in the feature's own units. The neighbor features are also exactly zero
whenever there is no neighboring peak, often for a quarter of the fragments or more, and a
log axis has no place for them. Those rows are drawn as a narrow **zero column** to the left
of the axis, labelled 0, with a dot at their median error. The zero column is colored against
its own busiest cell rather than the panel's - every zero lands in that one column, and on the
panel's scale it would be solid color whenever zeros are common - so compare its shape and
its dot with the rest of the panel, not its brightness. Features that already spread across
their axis - m/z, the log intensities, time, injection time piled at its maximum - stay
linear.

Some structure in the density is the acquisition, not the error. On Stellar gas-phase
fractionation runs the precursor m/z panel shows dark vertical stripes at every 25 Th:
the method places extra isolation windows there, so those precursor values carry about
twice the spectra of their neighbors.

Read the line first.

- **A sloped or curved line in the left panel** is a real dependence, and the model should
  be flattening it.
- **A flat line in the right panel** means the model captured that dependence.
- **A line that still slopes on the right** is error the model left behind.
- **A flat before-line** means that feature carries no information about the error here, and
  should be near zero in the importance chart.

After `qc` there is only the one line, and it is read as a forecast: a sloped line is a
dependence a model could exploit, and a panel full of flat lines is a warning that there
may be little for one to learn.

The panels cover every feature that was available, so the set changes with the data: no
injection time in the file means no injection-time panels, and temperature panels appear
only when the runs' temperatures were read - from `.raw` input, or `--temperature-dir` for
mzML.

## How the figures are made

Worth knowing because it explains the one visible artifact.

Axes, labels, trend lines and bars are SVG written directly. The density layers are PNGs
embedded as data URIs, encoded by a small writer over the zlib already used for mzML. There
is no plotting dependency: every managed charting library for .NET either wraps a native
rasterizer or brings a large dependency tree, and avoiding exactly that is part of why the
C# implementation exists.

Going straight to SVG rectangles produced a 6 MB file - one rectangle per cell, 76,000 of
them - which is not emailable. As quantized rasters the same figures come to 213 KB.

The artifact: the density layers are raster, so they do not follow the reader's light or
dark theme the way the vector layers do. The ramps run light-to-dark, which reads correctly
on either.

## What the report does not tell you

- **Whether the library was right.** A model trained against "theoretical" m/z values that
  carry someone else's calibration error will produce a confident-looking report and wrong
  corrections. See [spectral libraries](spectral-libraries.md).
- **Whether the right peak was matched** - not from the accuracy figures, anyway. An isotope
  match has a residual as tight as a real one. The Matching window section above is what
  answers this, and it is the reason that section exists - with one exception. On a ppm
  window, an offset of almost exactly one isotope spacing puts the isotope dead centre, and
  that section reads healthy too. See
  [the algorithm doc](algorithm.md#anchoring-the-window-on-the-monoisotopic-peak).
- **Whether the file is well-formed.** That is `mars verify`.
- **Whether the correction generalizes.** The held-out figure in the Model box - the
  out-of-fold MAD under cross-validation, the validation MAE otherwise - is the only guard,
  and it is computed on rows from the same cohort.
- **How much of the error is removable**, in a `qc` report. Only fitting a model answers
  that, which is what `calibrate` does.
