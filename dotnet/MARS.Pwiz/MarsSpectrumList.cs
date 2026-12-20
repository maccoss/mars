// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MARS.Core;
using Pwiz.Data.Common.Cv;
using Pwiz.Data.Common.Params;
using Pwiz.Data.MsData.Processing;
using Pwiz.Data.MsData.Spectra;

namespace MARS.Pwiz;

/// <summary>
/// A pwiz spectrum list that applies MARS's correction as spectra are pulled through it.
/// </summary>
/// <remarks>
/// <para>
/// This is the whole of the integration. MARS's science is untouched and reached through the
/// same <see cref="SpectrumCorrector"/> whichever format is being written, so all of them
/// carry the same values.
/// </para>
/// <para>
/// Derived from <c>SpectrumListBase</c> in <c>Pwiz.Data.MsData</c> rather than
/// <c>SpectrumListWrapper</c> in <c>Pwiz.Analysis</c>, at the cost of three delegating
/// members. Analysis references the Waters reader, which stages a native Windows-only
/// MassLynxRaw.dll into the output, and MARS ships four non-Windows artifacts. Nothing here
/// needs Analysis.
/// </para>
/// <para>
/// <b>Batched, because the model is where the time goes.</b> Writing one Astral run took 308 s,
/// of which the reader was 16.6 s and pwiz's encoder about 49 s - the remaining 243 s, 79% of
/// it, was scoring the model. pwiz's writers pull spectra one at a time, so left alone that
/// 243 s runs on one core. Instead of serving each pull straight through, this reads a batch
/// ahead and corrects the batch in parallel, then serves the batch one spectrum at a time as
/// the writer asks for them.
/// </para>
/// <para>
/// Reads stay sequential and single-threaded: they are 5% of the cost, and the vendor readers
/// are not thread-safe. Only the correction is parallel, and it is embarrassingly so - each
/// spectrum is independent, and <see cref="SpectrumCorrector"/> holds nothing mutable, taking
/// its scratch space as an argument. Results do not depend on scheduling, so the output is the
/// same however many threads run.
/// </para>
/// </remarks>
internal sealed class MarsSpectrumList : SpectrumListBase
{
    /// <summary>
    /// Spectra read ahead per thread. Enough that the parallel loop is not dominated by its
    /// own fan-out cost, small enough that the batch stays a few megabytes: an Astral MS2 is
    /// around 2,400 peaks, so two arrays of doubles is roughly 38 KB.
    /// </summary>
    private const int BatchPerThread = 4;

    private const int MaxBatch = 256;

    private readonly ISpectrumList _inner;
    private readonly IVendorCentroidingSpectrumList? _centroider;
    private readonly SpectrumCorrector? _corrector;
    private readonly TemperatureSet? _temperatures;
    private readonly double? _acquisitionStart;
    private readonly int _threads;
    private readonly DataProcessing? _processing;

    private readonly Worker _serial = new();
    private readonly Spectrum?[] _batch;
    private int _batchStart = -1;
    private int _batchCount;

    private long _correctorTicks;
    private long _readerTicks;

    /// <param name="processing">The history the output should give these spectra; see
    /// <see cref="Provenance"/>. The inner list's own when null.</param>
    public MarsSpectrumList(
        ISpectrumList inner, MzCalibrator? calibrator, CorrectionOptions options,
        double? acquisitionStart, TemperatureSet? temperatures, int threads,
        DataProcessing? processing = null)
    {
        _processing = processing;
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _centroider = inner as IVendorCentroidingSpectrumList;
        _corrector = calibrator is null ? null : new SpectrumCorrector(calibrator, options);
        _acquisitionStart = acquisitionStart;
        _temperatures = temperatures;
        _threads = threads <= 0 ? Environment.ProcessorCount : threads;
        _batch = new Spectrum?[Math.Min(MaxBatch, Math.Max(1, _threads) * BatchPerThread)];
    }

    public long SpectraSeen { get; private set; }

    public long SpectraCorrected { get; private set; }

    public long MonotonicityFixes { get; private set; }

    public long SpectraReverted { get; private set; }

    /// <summary>Wall time spent inside the reader, pulling spectra from the file.</summary>
    public TimeSpan ReaderTime => TimeSpan.FromTicks(Interlocked.Read(ref _readerTicks));

    /// <summary>
    /// Time spent applying the model, summed across threads - so it is CPU time rather than
    /// wall time, and on a parallel run it exceeds the elapsed time of the write.
    /// </summary>
    public TimeSpan CorrectorTime => TimeSpan.FromTicks(Interlocked.Read(ref _correctorTicks));

    public override int Count => _inner.Count;

    public override SpectrumIdentity SpectrumIdentity(int index) => _inner.SpectrumIdentity(index);

    public override DataProcessing? DataProcessing => _processing ?? _inner.DataProcessing;

    public override Spectrum GetSpectrum(int index, bool getBinaryData = false)
    {
        // Metadata-only pulls skip the batch entirely: there is nothing to correct, and
        // priming a batch of full spectra to answer one would be pure waste.
        if (_corrector is null || !getBinaryData || _threads <= 1) return Sequential(index, getBinaryData);

        int slot = index - _batchStart;
        bool inBatch = _batchStart >= 0 && slot >= 0 && slot < _batchCount;

        // Corrected, still held, not yet handed over.
        if (inBatch && _batch[slot] is not null) return Take(index);

        // In the batch but already handed over: the caller is re-reading a spectrum. Nothing
        // here promises single use - a consumer may look at a spectrum twice - so read it
        // again rather than refilling the batch around it or, worse, failing.
        if (inBatch) return Sequential(index, getBinaryData);

        // Outside the batch: start a new one here. That covers both the ordinary sequential
        // walk and a jump - a caller that skips ahead once and then walks in order, which is
        // what a writer filtering on MS level looks like, gets the read-ahead back rather
        // than losing it for the rest of the file.
        FillBatch(index);
        return _batchCount > 0 && index >= _batchStart && index < _batchStart + _batchCount
            ? Take(index)
            : Sequential(index, getBinaryData);
    }

    /// <summary>
    /// Reads one spectrum, centroided by the vendor when the run is stored as profile.
    /// </summary>
    /// <remarks>
    /// The reader centroids too, and both have to, or the model would be fitted on peak lists
    /// and applied to sampled curves. The features it is fitted on - fourteen of them counted
    /// from the peaks around a match - mean nothing on profile samples of the same ion, so
    /// training on one and correcting the other would put the model far outside anything it
    /// had seen.
    /// </remarks>
    private Spectrum Read(int index)
    {
        Spectrum spectrum = _inner.GetSpectrum(index, getBinaryData: true);
        if (_centroider is null) return spectrum;

        // Centroid every MS level and no non-MS trace; the reader applies the gate itself
        // now, so the profile test below only saves the second read on centroided runs.
        // See VendorReaders.CentroidLevels for why the set is ours and not IntegerSet.Positive.
        return spectrum.Params.HasCVParam(CVID.MS_profile_spectrum)
            ? _centroider.GetCentroidSpectrum(index, getBinaryData: true, VendorReaders.CentroidLevels)
            : spectrum;
    }

    protected override void DisposeCore() => _inner.Dispose();

    /// <summary>Hands over a spectrum the batch already corrected, and releases the slot.</summary>
    private Spectrum Take(int index)
    {
        int slot = index - _batchStart;
        Spectrum spectrum = _batch[slot]
                            ?? throw new InvalidOperationException(
                                $"Spectrum {index} is no longer held by the batch. GetSpectrum " +
                                "checks the slot before calling this, so reaching here means the " +
                                "batch bookkeeping is wrong.");

        // Dropped as soon as it is handed over: the writer encodes it and moves on, and
        // holding the whole batch alive until the next refill would double the footprint.
        _batch[slot] = null;
        return spectrum;
    }

    /// <summary>
    /// Reads the next batch sequentially, then corrects it in parallel.
    /// </summary>
    /// <remarks>
    /// Reading and correcting are separate phases rather than a pipeline. Overlapping them
    /// would save the read, which is 5% of the work, at the cost of a producer/consumer queue
    /// and the ordering it has to preserve. Two phases is a great deal easier to be sure of.
    /// </remarks>
    private void FillBatch(int start)
    {
        Array.Clear(_batch);
        _batchStart = start;
        _batchCount = Math.Min(_batch.Length, Count - start);
        if (_batchCount <= 0) return;

        long readStart = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i < _batchCount; i++)
            _batch[i] = Read(start + i);
        AddElapsed(ref _readerTicks, readStart);

        long seen = 0, corrected = 0, fixes = 0, reverted = 0;

        Parallel.For(
            0,
            _batchCount,
            new ParallelOptions { MaxDegreeOfParallelism = _threads },
            () => new Worker(),
            (i, _, worker) =>
            {
                Spectrum? spectrum = _batch[i];
                if (spectrum is not null) Correct(spectrum, worker);
                return worker;
            },
            worker =>
            {
                // Totals are summed here rather than incremented per spectrum, so the counters
                // need no interlocking in the hot loop.
                Interlocked.Add(ref seen, worker.Seen);
                Interlocked.Add(ref corrected, worker.Corrected);
                Interlocked.Add(ref fixes, worker.MonotonicityFixes);
                Interlocked.Add(ref reverted, worker.Reverted);
                Interlocked.Add(ref _correctorTicks, worker.Ticks);
            });

        SpectraSeen += seen;
        SpectraCorrected += corrected;
        MonotonicityFixes += fixes;
        SpectraReverted += reverted;
    }

    /// <summary>The unbatched path: read one spectrum and correct it on this thread.</summary>
    private Spectrum Sequential(int index, bool getBinaryData)
    {
        long readStart = System.Diagnostics.Stopwatch.GetTimestamp();
        Spectrum spectrum = getBinaryData ? Read(index) : _inner.GetSpectrum(index, false);
        AddElapsed(ref _readerTicks, readStart);

        if (_corrector is null || !getBinaryData) return spectrum;

        Correct(spectrum, _serial);
        Drain(_serial);
        return spectrum;
    }

    /// <summary>
    /// Folds a worker's counters into the totals and zeroes it.
    /// </summary>
    /// <remarks>
    /// Both paths have to accumulate. This one assigned the running totals instead, which was
    /// harmless only while the batched and unbatched paths never ran on the same list - so a
    /// single spectrum served outside the batch, which a re-read now is, would have reset the
    /// file's counts to one.
    /// </remarks>
    private void Drain(Worker worker)
    {
        SpectraSeen += worker.Seen;
        SpectraCorrected += worker.Corrected;
        MonotonicityFixes += worker.MonotonicityFixes;
        SpectraReverted += worker.Reverted;
        Interlocked.Add(ref _correctorTicks, worker.Ticks);

        worker.Seen = 0;
        worker.Corrected = 0;
        worker.MonotonicityFixes = 0;
        worker.Reverted = 0;
        worker.Ticks = 0;
    }

    /// <summary>
    /// Applies the model to one spectrum, in place, using this worker's scratch space.
    /// </summary>
    private void Correct(Spectrum spectrum, Worker worker)
    {
        if (spectrum.Params.CvParamValueOrDefault(CVID.MS_ms_level, 0) != 2) return;

        BinaryDataArray? mz = spectrum.GetMZArray();
        BinaryDataArray? intensity = spectrum.GetIntensityArray();
        if (mz is null || intensity is null || mz.Data.Count == 0) return;

        worker.Seen++;
        Fill(worker.Record, spectrum, mz, intensity);

        int peaks = mz.Data.Count;
        if (worker.Corrections.Length < peaks) worker.Corrections = new double[peaks];
        Span<double> corrected = worker.Corrections.AsSpan(0, peaks);

        // Corrected into scratch rather than in place: the corrector reverts a whole spectrum
        // when the correction would reorder its peaks, and it cannot revert what it has
        // already overwritten.
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        SpectrumCorrectionResult result =
            _corrector!.Correct(worker.Record, _temperatures, worker.Workspace, corrected);
        worker.Ticks += Elapsed(start);

        worker.MonotonicityFixes += result.MonotonicityFixes;
        if (result.Reverted) worker.Reverted++;
        if (!result.Corrected) return;

        worker.Corrected++;
        for (int i = 0; i < peaks; i++) mz.Data[i] = corrected[i];

        // These three restate values from the array that has just changed.
        ReadOnlySpan<double> original = worker.Record.MzArray.AsSpan(0, peaks);
        Shift(spectrum.Params, CVID.MS_base_peak_m_z, original, corrected);
        Shift(spectrum.Params, CVID.MS_lowest_observed_m_z, original, corrected);
        Shift(spectrum.Params, CVID.MS_highest_observed_m_z, original, corrected);

        // A spectrum or array can name a history of its own in place of the list's. Either
        // would now be out of date, so they take the list's, which records this correction.
        spectrum.DataProcessing = null;
        mz.DataProcessing = null;
    }

    /// <summary>
    /// Moves an m/z cvParam by the correction its nearest peak was given, if it is there.
    /// </summary>
    /// <remarks>
    /// Moved rather than recomputed from the corrected array. A vendor's base peak comes from
    /// the scan header and need not be exactly a stored peak, so recomputing could change which
    /// peak it names. When it is exactly one, this gives exactly that peak's corrected value.
    /// </remarks>
    private static void Shift(
        ParamContainer container, CVID term, ReadOnlySpan<double> original, ReadOnlySpan<double> corrected)
    {
        foreach (CVParam param in container.CVParams)
        {
            if (param.Cvid != term) continue;
            if (!double.TryParse(param.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                return;

            int nearest = original.BinarySearch(value);
            if (nearest < 0)
            {
                nearest = Math.Min(~nearest, original.Length - 1);
                if (nearest > 0 && value - original[nearest - 1] < original[nearest] - value) nearest--;
            }

            // Values are written to 12 decimals, so a stored peak can come back a hair off.
            double moved = Math.Abs(original[nearest] - value) < 1e-9
                ? corrected[nearest]
                : value + (corrected[nearest] - original[nearest]);
            param.Value = moved.ToString("R", CultureInfo.InvariantCulture);
            return;
        }
    }

    /// <summary>Copies what MARS's features are computed from out of a pwiz spectrum.</summary>
    private void Fill(SpectrumRecord record, Spectrum spectrum, BinaryDataArray mz, BinaryDataArray intensity)
    {
        Scan? scan = spectrum.ScanList.Scans.Count > 0 ? spectrum.ScanList.Scans[0] : null;

        record.Id = spectrum.Id;
        record.Index = spectrum.Index;
        record.ScanNumber = ScanNumberOf(spectrum.Id, spectrum.Index);
        record.MsLevel = 2;
        record.InstrumentConfigurationRef = null;
        record.FilterString = scan?.CvParam(CVID.MS_filter_string).Value;

        record.RetentionTime = Minutes(scan?.CvParam(CVID.MS_scan_start_time));

        // MARS holds injection time in seconds; the cvParam is in milliseconds.
        double injectionMs = scan?.CvParamValueOrDefault(CVID.MS_ion_injection_time, 0.0) ?? 0.0;
        record.InjectionTime = injectionMs > 0 ? injectionMs / 1000.0 : null;

        record.PrecursorMzCenter = 0;
        record.PrecursorMzLow = 0;
        record.PrecursorMzHigh = 0;
        if (spectrum.Precursors.Count > 0)
        {
            IsolationWindow window = spectrum.Precursors[0].IsolationWindow;
            double target = window.CvParamValueOrDefault(CVID.MS_isolation_window_target_m_z, 0.0);
            double lower = window.CvParamValueOrDefault(CVID.MS_isolation_window_lower_offset, 0.0);
            double upper = window.CvParamValueOrDefault(CVID.MS_isolation_window_upper_offset, 0.0);
            record.PrecursorMzCenter = target;
            record.PrecursorMzLow = target - lower;
            record.PrecursorMzHigh = target + upper;
        }

        record.ReportedTic = spectrum.Params.CvParamValueOrDefault(CVID.MS_total_ion_current, 0.0);

        int peaks = mz.Data.Count;
        if (record.MzArray.Length < peaks) record.MzArray = new double[peaks];
        if (record.IntensityArray.Length < peaks) record.IntensityArray = new double[peaks];

        // Summed here rather than taken from the TIC cvParam, because that is what the Python
        // matcher did and the log_tic and tic_injection_time features are defined on it.
        double summed = 0;
        for (int i = 0; i < peaks; i++)
        {
            record.MzArray[i] = mz.Data[i];
            double value = intensity.Data[i];
            record.IntensityArray[i] = value;
            summed += value;
        }

        record.PeakCount = peaks;
        record.SummedIntensity = summed;
        record.AcquisitionStartTime = _acquisitionStart;
        record.AbsoluteTime = (_acquisitionStart ?? 0) + (record.RetentionTime * 60.0);
    }

    private static long Elapsed(long since) =>
        (long)((System.Diagnostics.Stopwatch.GetTimestamp() - since)
               * (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));

    private static void AddElapsed(ref long target, long since) =>
        Interlocked.Add(ref target, Elapsed(since));

    /// <summary>
    /// A time cvParam in minutes, honouring the unit it declares.
    /// </summary>
    /// <remarks>
    /// Vendors differ: Thermo records scan start time in minutes, Bruker in seconds. Reading
    /// the value and assuming minutes made a 64-minute diaPASEF run look like 64 hours, which
    /// would have gone into the absolute_time feature and out again as noise. An absent or
    /// unrecognized unit is treated as minutes, which is mzML's default.
    /// </remarks>
    private static double Minutes(CVParam? param)
    {
        if (param is null) return 0.0;

        double value = param;
        return param.Units switch
        {
            CVID.UO_second => value / 60.0,
            CVID.UO_millisecond => value / 60_000.0,
            _ => value,
        };
    }

    /// <summary>
    /// Pulls the scan number out of a nativeID, falling back to the index. MARS uses this only
    /// for reporting, but a wrong number in a warning sends someone to the wrong spectrum.
    /// </summary>
    private static int ScanNumberOf(string id, int fallback)
    {
        const string marker = "scan=";
        int at = id.LastIndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return fallback;

        int start = at + marker.Length;
        int end = start;
        while (end < id.Length && char.IsDigit(id[end])) end++;

        return end > start &&
               int.TryParse(id.AsSpan(start, end - start), NumberStyles.Integer,
                   CultureInfo.InvariantCulture, out int scan)
            ? scan
            : fallback;
    }

    /// <summary>
    /// One thread's scratch space and running totals.
    /// </summary>
    /// <remarks>
    /// <see cref="SpectrumCorrector"/> is safe to share - it holds only the model and the
    /// options - provided every caller brings its own record, workspace and output buffer.
    /// This is what makes the correction parallel without any locking in the hot loop.
    /// </remarks>
    private sealed class Worker
    {
        public readonly SpectrumRecord Record = new();

        public readonly CorrectionWorkspace Workspace = new();

        public double[] Corrections = Array.Empty<double>();

        public long Seen;

        public long Corrected;

        public long MonotonicityFixes;

        public long Reverted;

        public long Ticks;
    }
}
