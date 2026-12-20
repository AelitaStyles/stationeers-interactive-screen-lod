// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

namespace ScreenLod;

/// <summary>
/// LOD band transition helpers for <see cref="ScreenLodManager"/>.
/// </summary>
internal static partial class ScreenLodManager {
	/// <summary>Transitions <paramref name="entry"/> to a live canvas band and frees any allocated snapshot proxy.</summary>
	private static void ApplyLiveLod(TrackedScreen entry, ScreenLodBand lod) {
		entry.CurrentLod = lod;
		entry.SetLiveScreenActive(true);
		ScreenProxyRenderer.HideAndRelease(entry.Proxy);
		entry.DesiredProxyResolution = 0;
		entry.HasFingerprint = false;
		entry.BackoffStep = 0;
		entry.UpdateRaycasterState(_aimedEntry, InteractRaycastDistSq);
	}

	/// <summary>Disables both the live canvas and proxy for <paramref name="entry"/> and releases its proxy texture.</summary>
	private static void SetCulled(TrackedScreen entry) {
		ScreenLodCapturePipeline.CancelWarmUp(entry);
		entry.CurrentLod = ScreenLodBand.Culled;
		entry.SetLiveScreenActive(false);
		ScreenProxyRenderer.HideAndRelease(entry.Proxy);
		entry.DesiredProxyResolution = 0;
		entry.HasFingerprint = false;
		entry.BackoffStep = 0;
		entry.UpdateRaycasterState(_aimedEntry, InteractRaycastDistSq);
	}
}
