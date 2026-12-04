# MARS v26.7.0 Release Notes

The HTML QC report gains an RMS row and calls each error figure by one name - the median absolute deviation it actually is, and "Out-of-fold MAD" under cross-validation; the numbers and the corrected mzML are unchanged.

## New Features

- **RMS in the HTML report's mass error box.** The summary box at the top of the QC report
  now has an RMS row alongside median absolute deviation, standard deviation and median -
  before and after correction for `calibrate`, as measured for `qc`. RMS is taken about
  zero and standard deviation about the mean, so the two differ when the error carries an
  offset. The figure was already in the text report (`RMS delta`); it is now in the HTML
  too. No change to the corrected mzML.

## Bug Fixes

- **The HTML report called one figure by two names.** The verdict line said "median
  absolute error" while the mass error box printed the same value as "Median absolute
  deviation". The figure is a median absolute deviation about the median, so the verdict
  now says so, for both `calibrate` and `qc`. The two are different statistics whenever
  the median error is away from zero. The cross-validation chart, titled "Median absolute
  residual per fold", was a third name for the same statistic and is now "Median absolute
  deviation of the residual per fold". Numbers are unchanged; only the wording moved.
- **"Validation MAE" in the Model box was not a mean absolute error under
  cross-validation.** With cross-validation on, that row carries the out-of-fold median
  absolute deviation, and it sat directly under a "Train MAE" that is a true mean absolute
  error. The row is now labelled "Out-of-fold MAD" when cross-validated, as the text
  report already did, and so is the same figure in `mars calibrate`'s console log, which
  called it "val MAE". The rest of the Model box follows suit: "Train MAE" is "On this data
  MAE", and the row counts read "Fitted on" and "Out-of-fold rows", since a cross-validated
  model is fitted on every row and has no held-out split. Without cross-validation the
  labels are unchanged.
