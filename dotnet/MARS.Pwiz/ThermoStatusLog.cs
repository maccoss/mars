// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using MARS.Core;
using Pwiz.Vendor.Thermo;
using ThermoFisher.CommonCore.Data.Interfaces;

namespace MARS.Pwiz;

/// <summary>
/// Reads the RF generator temperatures from a Thermo <c>.raw</c> file's status log.
/// </summary>
/// <remarks>
/// <para>
/// The status log is the instrument's record of its own readbacks - voltages, currents,
/// temperatures - sampled through the run, several hundred times in a 24 minute Stellar run.
/// The temperature CSVs MARS used to need were this same log, exported one sensor at a time.
/// Reading it here removes that export.
/// </para>
/// <para>
/// pwiz does not surface the status log, so this opens the file a second time through
/// <see cref="ThermoRawFile"/>, which selects the MS controller, and asks the SDK for the
/// log's plottable traces. A second handle is cheap next to reading the spectra, and the SDK
/// opens for shared reading.
/// </para>
/// </remarks>
internal static class ThermoStatusLog
{
    public static TemperatureSet Read(string path)
    {
        using var file = new ThermoRawFile(path);
        IRawDataPlus raw = file.Raw;

        var traces = new List<(string, IReadOnlyList<double>, IReadOnlyList<string>)>();
        foreach (KeyValuePair<string, int> entry in raw.StatusLogPlottableData ?? Array.Empty<KeyValuePair<string, int>>())
        {
            // Only the labels that name an RF generator temperature are fetched; the rest of
            // the log is a hundred-odd readings MARS has no use for.
            if (StatusLogTemperatures.FeatureOf(entry.Key) is null) continue;

            ISingleValueStatusLog log = raw.GetStatusLogAtPosition(entry.Value);
            if (log?.Times is null || log.Values is null) continue;
            traces.Add((entry.Key, log.Times, log.Values));
        }

        return StatusLogTemperatures.FromTraces(traces, System.IO.Path.GetFileName(path));
    }
}
