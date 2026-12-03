// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MARS.Core;

/// <summary>
/// Turns an instrument status log into the RF generator temperature traces MARS uses as
/// features.
/// </summary>
/// <remarks>
/// <para>
/// The status log is a set of named readings sampled through the run. On a Stellar the four
/// MARS uses are labelled, exactly:
/// <list type="bullet">
/// <item><c>RFA1 Temperature {°C}</c></item>
/// <item><c>RFA2 Temperature {°C}</c></item>
/// <item><c>RFC1 Temp {°C}</c></item>
/// <item><c>RFC2 Temperature {°C}</c></item>
/// </list>
/// RFC1 says "Temp" where the others say "Temperature", and it sits beside
/// <c>RFC1 Diode A Temp {°C}</c> and <c>RFC1 Diode B Temp {°C}</c>, which are a different
/// sensor. So the match is anchored: the generator name, then the word, then the unit, and
/// nothing in between.
/// </para>
/// <para>
/// This lives in Core rather than beside the reader so the matching can be tested without a
/// vendor SDK. The reader hands over labels, times and the values as the log formats them.
/// </para>
/// </remarks>
public static class StatusLogTemperatures
{
    private static readonly Regex SensorLabel = new(
        @"^(?<sensor>RF[AC][12]) Temp(?:erature)? *[{(]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// The temperature feature a status log label is the reading for, or null when it is not
    /// one of the RF generator temperatures.
    /// </summary>
    public static MarsFeature? FeatureOf(string label)
    {
        Match match = SensorLabel.Match(label.Trim());
        if (!match.Success) return null;

        return match.Groups["sensor"].Value switch
        {
            "RFA1" => MarsFeature.Rfa1Temp,
            "RFA2" => MarsFeature.Rfa2Temp,
            "RFC1" => MarsFeature.Rfc1Temp,
            "RFC2" => MarsFeature.Rfc2Temp,
            _ => null,
        };
    }

    /// <summary>
    /// Builds the temperature set from a status log's plottable traces.
    /// </summary>
    /// <param name="traces">
    /// Each reading the log carries: its label, the retention time of every sample in minutes,
    /// and the values as the log formats them.
    /// </param>
    /// <param name="source">Named on each trace, for messages: usually the file name.</param>
    /// <remarks>
    /// A value that does not parse as a number is skipped rather than read as zero, the same
    /// rule the CSV reader follows. A sensor with no readable value gets no trace at all, so
    /// it counts as missing for that run rather than as a temperature no run had.
    /// </remarks>
    public static TemperatureSet FromTraces(
        IEnumerable<(string Label, IReadOnlyList<double> TimeMinutes, IReadOnlyList<string> Values)> traces,
        string source)
    {
        var found = new Dictionary<MarsFeature, TemperatureData>();
        foreach ((string label, IReadOnlyList<double> times, IReadOnlyList<string> values) in traces)
        {
            if (FeatureOf(label) is not MarsFeature feature || found.ContainsKey(feature)) continue;

            int n = Math.Min(times.Count, values.Count);
            var keptTimes = new List<double>(n);
            var keptReadings = new List<double>(n);
            for (int i = 0; i < n; i++)
            {
                if (!double.IsFinite(times[i])) continue;
                if (!double.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double reading)
                    || !double.IsFinite(reading))
                {
                    continue;
                }

                keptTimes.Add(times[i]);
                keptReadings.Add(reading);
            }

            if (keptTimes.Count == 0) continue;

            string name = $"{MarsFeatures.TemperatureSourceOf(feature)} ({source} status log)";
            found[feature] = new TemperatureData(keptTimes.ToArray(), keptReadings.ToArray(), name);
        }

        return new TemperatureSet
        {
            Rfa2 = found.GetValueOrDefault(MarsFeature.Rfa2Temp),
            Rfc2 = found.GetValueOrDefault(MarsFeature.Rfc2Temp),
            Rfa1 = found.GetValueOrDefault(MarsFeature.Rfa1Temp),
            Rfc1 = found.GetValueOrDefault(MarsFeature.Rfc1Temp),
        };
    }
}
