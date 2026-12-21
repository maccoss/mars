// Copyright (c) University of Washington 2026. Licensed under the MIT License.
// The index and checksum at the end of an indexed mzML: correcting them on the way out, and
// noticing when they are wrong. Needs no pwiz.

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MARS.Core;
using MARS.IO;
using Xunit;

namespace MARS.Test;

public sealed class MzMLTrailerTest : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "mars-trailer-" + Guid.NewGuid().ToString("N")[..12]);

    public MzMLTrailerTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A locked temp file must not fail the suite.
        }
    }

    /// <summary>
    /// pwiz's writer records the offset of the whitespace before the index list, and a digest
    /// that stops one byte short. Both have to come out right, whatever sizes the bytes arrive
    /// in: the tag being looked for can be split between two writes.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(4096)]
    [InlineData(int.MaxValue)]
    public void AWrongTrailerIsCorrected(int chunk)
    {
        byte[] right = Synthetic(spectra: 40);
        string text = Encoding.UTF8.GetString(right);
        long at = text.IndexOf("<indexList ", StringComparison.Ordinal);
        string wrong = Regex.Replace(text, "<indexListOffset>[0-9]+<", $"<indexListOffset>{at - 3}<");
        wrong = Regex.Replace(wrong, "<fileChecksum>[0-9a-f]+<", "<fileChecksum>" + new string('0', 40) + "<");
        Assert.NotEqual(text, wrong);

        Assert.Equal(text, Encoding.UTF8.GetString(PassThrough(Encoding.UTF8.GetBytes(wrong), chunk)));
    }

    /// <summary>
    /// Once pwiz writes both numbers correctly this must become a no-op, so that taking a newer
    /// pwiz needs no change here.
    /// </summary>
    [Fact]
    public void ARightTrailerIsLeftAlone()
    {
        byte[] right = Synthetic(spectra: 40);
        Assert.Equal(right, PassThrough(right, 1000));
    }

    /// <summary>The corrected offset can have more digits than the one it replaces.</summary>
    [Fact]
    public void TheOffsetMayChangeLength()
    {
        byte[] right = Synthetic(spectra: 40);
        string wrong = Regex.Replace(
            Encoding.UTF8.GetString(right), "<indexListOffset>[0-9]+<", "<indexListOffset>9<");

        Assert.Equal(right, PassThrough(Encoding.UTF8.GetBytes(wrong), 512));
    }

    /// <summary>A file with no index has no trailer to correct and must come through whole.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("<mzML><run/></mzML>")]
    public void AFileWithoutAnIndexIsCopied(string content) =>
        Assert.Equal(content, Encoding.UTF8.GetString(PassThrough(Encoding.UTF8.GetBytes(content), 5)));

    /// <summary>
    /// The index a file had before its arrays were rewritten: every offset is a plausible number,
    /// and none of them is where the spectrum now is.
    /// </summary>
    [Fact]
    public void AnIndexFromBeforeTheFileChangedIsReported()
    {
        string text = Encoding.UTF8.GetString(Synthetic(spectra: 20));
        string stale = text.Replace("<run id=\"synthetic\"", "<run id=\"a-longer-name-than-before\"", StringComparison.Ordinal);

        IndexValidationResult result = Validate(stale);
        Assert.False(result.IsValid);
        Assert.Contains(result.BadOffsets, b => b.StartsWith("indexListOffset", StringComparison.Ordinal));
        Assert.Contains(result.BadOffsets, b => b.StartsWith("spectrum", StringComparison.Ordinal));
    }

    /// <summary>
    /// An offset that lands on a spectrum, only not the one it names. Checking for a start tag
    /// alone passes this, and a reader would silently serve the wrong scan.
    /// </summary>
    [Fact]
    public void AnOffsetToTheWrongSpectrumIsReported()
    {
        string text = Encoding.UTF8.GetString(Synthetic(spectra: 20));
        string[] offsets = Regex.Matches(text, "scan=[0-9]+\">([0-9]+)</offset>")
            .Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(20, offsets.Length);

        string swapped = text.Replace($">{offsets[4]}</offset>", $">{offsets[5]}</offset>", StringComparison.Ordinal);

        IndexValidationResult result = Validate(swapped);
        string problem = Assert.Single(result.BadOffsets);
        Assert.Contains("scan=5'", problem, StringComparison.Ordinal);
        Assert.Contains("scan=6'", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void ASoundFileValidates()
    {
        IndexValidationResult result = Validate(Encoding.UTF8.GetString(Synthetic(spectra: 20)));
        Assert.True(result.IsValid, string.Join("; ", result.BadOffsets));
        Assert.True(result.ChecksumPresent);
        Assert.Equal(20, result.SpectrumOffsets);
    }

    /// <summary>
    /// A payload larger than the decompressor's internal buffer must still decode. Inflating in
    /// place used to corrupt the compressed bytes still waiting to be read, which no small
    /// spectrum could surface.
    /// </summary>
    [Fact]
    public void LargeCompressedArraysDecodeCorrectly()
    {
        string path = Path.Combine(_directory, "large.mzML");
        SyntheticMzML.Write(path, spectrumCount: 3, chromatogramCount: 0, peaksPerSpectrum: 20000);

        int seen = 0;
        foreach (SpectrumRecord spectrum in MzMLFile.ReadSpectra(MzMLFile.Inspect(path), msLevel: null))
        {
            seen++;
            Assert.Equal(20000, spectrum.PeakCount);
            for (int i = 0; i < spectrum.PeakCount; i++)
            {
                // Written rounded to 6 decimals and ascending, which corrupt bytes are not.
                double value = spectrum.MzArray[i];
                Assert.Equal(Math.Round(value, 6), value);
                if (i > 0) Assert.True(value > spectrum.MzArray[i - 1]);
            }
        }

        Assert.Equal(3, seen);
    }

    private byte[] Synthetic(int spectra)
    {
        string path = Path.Combine(_directory, "synthetic.mzML");
        SyntheticMzML.Write(path, spectra, chromatogramCount: 1);
        return File.ReadAllBytes(path);
    }

    private static byte[] PassThrough(byte[] content, int chunk)
    {
        using var output = new MemoryStream();
        using (var stream = new MzMLTrailerStream(output))
        {
            for (int at = 0; at < content.Length;)
            {
                int length = Math.Min(chunk, content.Length - at);
                stream.Write(content, at, length);
                at += length;
            }

            Assert.Equal(content.Length, stream.Length);
            stream.Complete();
        }

        return output.ToArray();
    }

    private IndexValidationResult Validate(string content)
    {
        string path = Path.Combine(_directory, "validate.mzML");
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return MzMLValidator.Validate(path);
    }
}
