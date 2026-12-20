# How MARS writes mzML

MARS changes the m/z values of the MS2 spectra it corrects, and records that it did. The file
itself is written by [ProteoWizard](https://github.com/ProteoWizard/pwiz), the code behind
msconvert, whether the input was a vendor file or an mzML.

- [What changes and what does not](#what-changes-and-what-does-not)
- [Provenance](#provenance)
- [Index and checksum](#index-and-checksum)
- [Binary arrays](#binary-arrays)
- [Verifying output](#verifying-output)
- [Memory and speed](#memory-and-speed)
- [Why it used to be different](#why-it-used-to-be-different)

## What changes and what does not

In each MS2 spectrum MARS corrects:

| | |
|---|---|
| m/z array | Corrected |
| `base peak m/z`, `lowest observed m/z`, `highest observed m/z` | Moved by the correction of the peak they describe, since they restate values from that array |
| Everything else | As it was: intensities, scan times, precursors and isolation windows, filter strings, vendor parameters |

MS1 spectra and chromatograms are copied unchanged. No spectrum is added or removed, and every
spectrum keeps its native ID.

In the file header MARS adds the record described below. Values are the same as the input's; the
text is not, because the file is written afresh. Compare files with `mars compare`, not `cmp`.

## Provenance

mzML asks any program that changes a file to say so, and keeps the record in three lists.
Corrected files written by 26.7.0 and earlier carry none of it.

**`softwareList`** names the program and its version:

```xml
<software id="MARS_{version}" version="{version}">
  <cvParam cvRef="MS" accession="MS:1000799" name="custom unreleased software tool" value="MARS"/>
</software>
```

The PSI-MS vocabulary has no term for MARS. `MS:1000799` takes the program's name as its value and
is what the vocabulary offers software without a term of its own. It is meant as a stopgap: a
published tool should request one, and when MARS has one it replaces this.

**`dataProcessingList`** says what was done, in order, with each step naming its software. MARS
keeps every step the input already recorded and adds its own after them:

```xml
<dataProcessing id="MARS_mz_calibration">
  <processingMethod order="0" softwareRef="pwiz"> ... Conversion to mzML ... </processingMethod>
  <processingMethod order="1" softwareRef="pwiz"> ... peak picking ... </processingMethod>
  <processingMethod order="2" softwareRef="pwiz_4.0.26352"> ... Conversion to mzML ... </processingMethod>
  <processingMethod order="3" softwareRef="MARS_{version}">
    <cvParam cvRef="MS" accession="MS:1001485" name="m/z calibration" value=""/>
    <userParam name="MARS corrected" value="m/z of the MS2 spectra"/>
  </processingMethod>
</dataProcessing>
```

Step 2 is there because reading an mzML and writing it again is a conversion too. From a `.raw`
there is only the one conversion. Where the run holds profile spectra, MARS has the vendor's
library centroid them as it reads, and that is recorded as a `peak picking` step.

Only `spectrumList` refers to this history. The chromatograms are not corrected, so
`chromatogramList` goes on referring to the history it came with.

**`sourceFileList`** gains the file MARS read, with its format, native ID format and SHA-1. The
entries already there are kept, so a file corrected from an mzML still names the `.raw` that mzML
came from.

Correcting a file that MARS has already corrected adds a second calibration step rather than
replacing the first, so a file corrected twice by mistake can be recognised.

mzXML carries the same software and processing steps. mgf has nowhere to put them.

The header is plain text at the top of the file, so this shows which MARS made one:

```bash
head -c 20000 run-mars.mzML | grep "MARS_"
```

## Index and checksum

Every mzML is written indexed; DIA-NN fails silently on a file that is not. The offsets are
recorded as each element is written, so they describe the output and not the input. An input
without an index gains one.

The `fileChecksum` is SHA-1 over every byte from the start of the file **up to and including the
`<fileChecksum>` opening tag**.

pwiz's .NET writer currently gets two numbers in the trailer slightly wrong. `indexListOffset`
names the line break before `<indexList` rather than the element, and the digest stops one byte
short, before the `>` of the opening tag. `MzMLTrailerStream` corrects both as the bytes go to
disk. It leaves a trailer that is already right alone, so it needs no change when pwiz fixes
them.

## Binary arrays

MARS matches the precision and compression the input used, separately for m/z and intensity,
because m/z is commonly 64-bit where intensity is 32-bit. They are read from the first spectrum
and applied to the whole file. Left to its default pwiz writes 64-bit **uncompressed**, which made
a Stellar run 61% larger. A vendor file has no encoding to match and gets 64-bit zlib.

**Compressed bytes are not portable.** The zlib each runtime ships is not the same, so the same
input compresses to different bytes on Windows and Linux even though the values are identical.
Equivalence is therefore defined on decoded values throughout.

Correcting makes the m/z arrays less compressible, so a corrected file is larger than its input.
How much depends on the model: about a third for a 1.5 GB Stellar run with a model trained on real
identifications (1.49 GB to 1.96 GB). Nothing is added to the spectra.

## Verifying output

Writing is testable independently of any science:

```bash
mars verify run.mzML
```

This writes the file back through the same writer without correcting anything, then checks that the
result:

- decodes to bit-identical m/z and intensity arrays,
- has an `indexListOffset` that lands on the index list, and an index whose every offset lands on
  the element with the id it names,
- has a SHA-1 checksum that validates.

`mars apply --validate` makes the last two checks on a corrected file. If something looks wrong
with one, run `verify` on its input first. It separates "the file handling is broken" from "the
model is doing something strange", and those have very different fixes.

The same has been checked in a search engine. DIA-NN 2.3.2 searched a Stellar mzML and the copy
`verify` writes of it, with the same settings, and reported the same figures for both: the retention
time window, the mass accuracy it chose, the numbers of target and decoy matches, and 4,653
precursors at 1% FDR. Skyline has not been tried.

To compare two files that were produced independently, use decoded values rather than `cmp`:

```bash
mars compare a.mzML b.mzML --validate
```

## Memory and speed

Spectra are read, corrected and written as a stream, so memory does not grow with the file. The
exception is an mzML with no index, which pwiz has to read whole; run it through msconvert first
if it is large.

Scoring the model runs on every thread `--threads` allows, and thread count does not affect the
output. Compressing the arrays happens inside pwiz's writer on one thread, and that is now most of
the time a write takes. On a
1.5 GB Stellar mzML with 12 threads a write takes 92 s, against 20 s for the writer it replaced,
which compressed on every thread.

## Why it used to be different

Up to 26.7.0, an mzML made from an mzML was written by MARS itself: it copied the input byte for
byte and replaced only the m/z arrays. That came from experience with the Python implementation,
where two general-purpose serializers had each produced valid mzML that DIA-NN and SeeMS could not
read.

Copying the header byte for byte is also why nothing in those files says MARS made them, and why
the base peak and m/z range terms kept their uncorrected values. The original worry does not carry
over to pwiz, which is what wrote the mzML in the first place, and files made from a `.raw` have
been written this way since MARS could read one.

Corrected files written by MARS 0.1.0 to 0.1.2 have a further problem: the index was copied from
the input along with everything else, so its offsets are those of the file **before** correction.
That was fixed in 0.1.3. `mars compare original.mzML corrected.mzML --validate` reports it as an
invalid index; correct the original again with a current MARS. `mars verify` does not report it,
because it checks the copy it writes, which gets an index of its own.

MARS will not take such a file, or any other mzML whose index points a spectrum at the wrong
place, as input. pwiz reads an mzML through its index and names each spectrum by the index entry,
so a wrong offset would put one scan's peaks under another scan's id without any error. MARS checks
every offset before it starts, which takes about a second for a 1.5 GB run, and stops with an error
naming the first wrong one. An mzML with no index is read in order and needs no check. An `indexListOffset` a few bytes early, as in every mzML that MARS 26.7.0 made from a vendor file, is
reported by `--validate` but does not stop MARS: pwiz still finds the index, and its offsets are right.
