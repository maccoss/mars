// Copyright (c) University of Washington 2026. Licensed under the MIT License.

using MARS.Core;
using Pwiz.Data.Common.Cv;
using Pwiz.Data.MsData.Spectra;

namespace MARS.Pwiz;

/// <summary>
/// Reads a spectrum's isolation window from a pwiz spectrum the way <c>MzMLSpectrumParser</c>
/// reads it from mzML.
/// </summary>
/// <remarks>
/// A model is trained on what one reader says and applied to what another says: an mzML is
/// matched through MARS's own parser and corrected through pwiz. The two have to give the same
/// precursor m/z, or the model is scored on a feature value it was never trained on. An mzML
/// that records a selected ion but no isolation window was corrected with a precursor m/z of 0
/// before this was shared, and moved the m/z values of a Stellar test file by up to 0.05 Th.
/// </remarks>
internal static class PrecursorWindow
{
    /// <summary>Half the width given to a window known only by its selected ion, as the
    /// Python implementation did.</summary>
    private const double SelectedIonHalfWidth = 0.5;

    /// <summary>
    /// Sets the record's precursor m/z centre and bounds: from the first precursor's isolation
    /// window when it has a target, otherwise from its first selected ion, otherwise 0.
    /// </summary>
    public static void Set(SpectrumRecord record, Spectrum spectrum)
    {
        record.PrecursorMzCenter = 0;
        record.PrecursorMzLow = 0;
        record.PrecursorMzHigh = 0;
        if (spectrum.Precursors.Count == 0) return;

        Precursor precursor = spectrum.Precursors[0];
        IsolationWindow window = precursor.IsolationWindow;
        if (window.HasCVParam(CVID.MS_isolation_window_target_m_z))
        {
            double target = window.CvParamValueOrDefault(CVID.MS_isolation_window_target_m_z, 0.0);
            record.PrecursorMzCenter = target;
            record.PrecursorMzLow = target - window.CvParamValueOrDefault(CVID.MS_isolation_window_lower_offset, 0.0);
            record.PrecursorMzHigh = target + window.CvParamValueOrDefault(CVID.MS_isolation_window_upper_offset, 0.0);
            return;
        }

        if (precursor.SelectedIons.Count > 0 && precursor.SelectedIons[0].HasCVParam(CVID.MS_selected_ion_m_z))
        {
            double mz = precursor.SelectedIons[0].CvParamValueOrDefault(CVID.MS_selected_ion_m_z, 0.0);
            record.PrecursorMzCenter = mz;
            record.PrecursorMzLow = mz - SelectedIonHalfWidth;
            record.PrecursorMzHigh = mz + SelectedIonHalfWidth;
        }
    }
}
