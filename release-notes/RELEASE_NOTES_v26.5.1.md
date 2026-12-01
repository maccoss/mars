# MARS v26.5.1 Release Notes

Stops the m/z anchor from shifting runs by an offset it read from noise, and stops matching DIA-NN decoys; recalibrate any run calibrated against a DIA-NN library.

## Bug Fixes

- **The m/z anchor no longer takes its offset from noise.** It samples spectra from the
  head of each run and relies on the library's RT windows to keep out peptides that have not
  eluted. Entries with no RT window got through at every retention time, so with a DIA-NN
  library - whose decoys and unreported targets carry no window - the whole sample could
  come from spectra recorded before anything eluted. On a three-run Stellar cohort it came
  from the first 0.3 to 1.2 minutes, ahead of the earliest library peptide at 1.6, and the
  anchor shifted the replicates by -0.37, -1.21 and -1.18 Th when DIA-NN put them within
  0.1 Th. The model then used acquisition time to tell the runs apart and learned a
  different whole-isotope correction for each. Now:
  - Where any library entry has an RT window, entries without one are left out of the
    anchor's sample, and spectra before the earliest window are passed over.
  - The answer must clear the background - the count one 13C spacing below it, where no
    part of the fragment sits - by 1.5 times, or the anchor reports no clear offset and the
    run is matched unshifted, with a warning. A background window the sample never
    reached counts as no clear offset rather than as zero.
  - The isotope step-down no longer steps below the -1.3 Th scan range, where it could
    reach about -2.2 Th on noise and be confirmed by a background it had not sampled.
- **DIA-NN decoys are no longer matched.** The DIA-NN reader now drops library precursors
  flagged in the `Decoy` column, and gives decoy rows in the report no RT window. It also
  drops entries the report does not identify in the runs being processed, which would
  otherwise be tried against every spectrum; a report that identifies nothing in these runs
  still keeps every entry, as before. On the cohort above that is 2,079 decoys and 692
  unreported targets that were being matched across all 218,777 spectra. The decoy column
  is matched ignoring case, spaces and underscores (`Decoy`, `decoy`, `is_decoy`,
  `IsDecoy`), as an integer of any width or a boolean, and the log says how decoys were
  handled - or warns when the library has no decoy column and the report gives nothing to
  fall back on. A report that shares no `Precursor.Id` with the library - one from a
  different search - drops nothing: every entry is kept, as before, with a warning that the
  two files do not match.
- **Help names the DIA-NN library by what `--out-lib` writes.** Help text, docs and the
  error for a report passed as the library now say the library is the `--out-lib` file,
  such as `lib.parquet`, not only `report-lib.parquet`. Any name was always read.

**Changes written output** for any run calibrated with a DIA-NN library that carries decoys
or entries the report does not identify, and for any run the anchor previously shifted on a
noise maximum. Recalibrate those runs.
