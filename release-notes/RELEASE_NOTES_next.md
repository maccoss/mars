# MARS vNEXT Release Notes

Corrected files now record that MARS made them, with its version, and every format is written by ProteoWizard. **Written output changes**: the corrected m/z values are the same, the rest of the file is not byte-identical to what 26.7.0 wrote.

## New Features

- **Corrected files say they were made by MARS, and with which version.** mzML expects a
  program that changes a file to add itself to the file's history, and MARS did not, so a
  corrected file could only be told from its original by name. The header now has:
  - MARS and its version in `softwareList`;
  - an `m/z calibration` step naming MARS in `dataProcessingList`, after the steps the input
    already recorded. The spectra refer to it; the chromatograms, which MARS does not change,
    do not;
  - the file MARS read in `sourceFileList`, with its format and SHA-1, beside the sources the
    input already listed.

  mzMLb and mzXML carry the software and the step too. PSI-MS has no term for MARS, so it is
  recorded under `custom unreleased software tool` with the value `MARS`. See
  [docs/mzml-output.md](https://github.com/maccoss/mars/blob/main/docs/mzml-output.md#provenance).

## Bug Fixes

- **Base peak and m/z range now match the corrected spectrum.** `base peak m/z`, `lowest
  observed m/z` and `highest observed m/z` kept their values from before correction, so they
  disagreed with the m/z array beside them. Each now moves with the peak it describes.
- **The index offset and checksum of an mzML made from a vendor file were slightly wrong.**
  `indexListOffset` pointed at the line break before the index rather than at the index, and
  the SHA-1 `fileChecksum` did not validate. Both come from ProteoWizard's writer, and MARS now
  corrects them as it writes. The per-spectrum offsets were right, and so were files made from
  an mzML.
- **Index checks are stricter.** `mars verify` and `--validate` now also report an offset that
  lands on a different spectrum from the one it names, and an `indexListOffset` that is not at
  the index.
- **A vendor file whose spectra give a selected ion but no isolation window is now matched on
  the selected ion.** Its precursor m/z was read as 0. MARS's own mzML reader has always fallen
  back to the selected ion, plus and minus 0.5 m/z, and the vendor reader now does the same.
  **This changes the written output** of such files; Thermo files record isolation windows and
  are not affected.

## Files from MARS 0.1.0 to 0.1.2

Corrected files from these versions carry the index of the file as it was **before** correction,
so its offsets are wrong. This was fixed in 0.1.3, but the files themselves are still affected.
`mars compare original.mzML corrected.mzML --validate` reports one as an invalid index. Correct
the original again to replace it.

MARS now refuses such a file as input, and any other mzML whose index points a spectrum at the
wrong place, before it does any work. It reads mzML through the index, so it would otherwise
write one scan's peaks under another scan's id. 26.7.0 read the file in order and was not
affected.

## Performance

- **Writing mzML from mzML is slower**: 92 s against 20 s for a 1.5 GB Stellar file on 12
  threads. ProteoWizard compresses on one thread, where the writer it replaces used all of them.
- **`--threads` now covers reading as well as scoring.** ProteoWizard reads an mzML ahead on
  threads of its own, and was given the whole `--threads` count on top of MARS's, so a run
  could use about twice the cores asked for. The count is now divided: a quarter for reading
  (2 to 8, none below 4 threads), the rest for scoring.
- **Checking an index is much faster**: 7 s against 72 s on a 98,280-spectrum file. It had been
  reading the rest of the index again for every spectrum.

## Breaking Changes

- **mzML made from mzML is written by ProteoWizard instead of by MARS.** MARS used to copy the
  input and replace the bytes it changed, which is why the header said nothing about it. Over a
  98,280-spectrum Stellar run the two give the same m/z and intensity in all 92,537,249 peaks.
  What differs is the text around them: attribute spacing, line endings, number formatting and
  the new header entries. An mzML with no index now comes out with one.
- **A MARS built without ProteoWizard can no longer write corrected files.** Released binaries
  all include it.
