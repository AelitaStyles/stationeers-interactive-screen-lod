// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using Assets.Scripts;
using UnityEngine;

namespace ScreenLod;

/// <summary>
/// Frame evaluation and live-canvas budget enforcement for <see cref="ScreenLodManager"/>.
/// </summary>
internal static partial class ScreenLodManager {
	/// <summary>Unsubscribes camera callbacks and releases tracked proxies when the active runner is destroyed.</summary>
	internal static void OnRunnerDestroyed(ScreenLodRunner runner) {
		ScreenLodCapturePipeline.UnsubscribePostRender();
		if (_instance == runner) {
			_instance = null;
			CleanupAllTracked();
		}
	}

	/// <summary>
	/// Evaluates tiered LOD states, enforces the Live Canvas Budget, and schedules two-phase proxy captures.
	/// </summary>
	internal static void TickLateUpdate(ref Vector3 lastCamPos, ref int coldPhase) {
		EffectiveLodSettings settings = ScreenLodConfig.Current;
		if (GameManager.IsBatchMode || !settings.Enabled || _trackedList.Count == 0) {
			return;
		}

		Camera mainCam = Camera.main;
		if (mainCam == null) {
			ScreenLodCapturePipeline.SetFrameCamera(null);
			return;
		}
		ScreenLodCapturePipeline.SetFrameCamera(mainCam);

		Transform camTf = mainCam.transform;
		Vector3 camPos = camTf.position;
		bool camMoved = (camPos - lastCamPos).sqrMagnitude > 0.0025f;
		if (camMoved) {
			lastCamPos = camPos;
		}

		float now = Time.unscaledTime;
		ScreenLodCapturePipeline.FinaliseCompletedWarmUps(settings, now);
		SweepTrackedEntries(camPos, camTf.forward, camMoved, now, settings, ref coldPhase);
		ApplyLiveBudget(settings);
		ScreenLodCapturePipeline.ProcessVisibleProxiesAndScheduleCaptures(
			_proxyVisibleEntries,
			_liveCandidates.Count,
			_aimedEntry,
			InteractRaycastDistSq,
			settings,
			now
		);
	}

	/// <summary>
	/// Sweeps tracked entries, evaluating Hot entries every frame and distant Cold entries in time-sliced batches.
	/// </summary>
	private static void SweepTrackedEntries(
		Vector3 camPos,
		Vector3 camForward,
		bool camMoved,
		float now,
		EffectiveLodSettings settings,
		ref int coldPhase
	) {
		_liveCandidates.Clear();
		_proxyVisibleEntries.Clear();

		float distMult = settings.DistanceMultiplier;
		float hotZoneDistSq = (BaseHotZoneRadius * distMult) * (BaseHotZoneRadius * distMult);
		int coldStride = Mathf.Clamp(_trackedList.Count / 48, 1, 8);
		coldPhase = (coldPhase + 1) % coldStride;

		for (int i = _trackedList.Count - 1; i >= 0; i--) {
			TrackedScreen entry = _trackedList[i];
			if (!entry.IsValidForEvaluation) {
				RemoveTrackedAt(i);
				continue;
			}

			if (IsHotEntry(entry, coldStride, hotZoneDistSq, camMoved) || (i % coldStride) == coldPhase) {
				EvaluateEntryState(entry, camPos, camForward, now, settings);
			}

			ClassifyVisibleEntry(entry);
		}
	}

	/// <summary>Returns <c>true</c> when <paramref name="entry"/> belongs to the per-frame Hot evaluation tier.</summary>
	private static bool IsHotEntry(TrackedScreen entry, int coldStride, float hotZoneDistSq, bool camMoved) {
		return coldStride == 1
			|| entry.DirtyImmediate
			|| entry.CurrentLod <= ScreenLodBand.LiveView
			|| entry.DesiredBand <= ScreenLodBand.LiveView
			|| entry.IsWarmingUp
			|| ReferenceEquals(entry, _aimedEntry)
			|| entry.LastDistSq <= hotZoneDistSq
			|| (entry.InFadeRamp && camMoved);
	}

	/// <summary>Routes a front-facing renderable entry into the live-budget or visible-proxy queue.</summary>
	private static void ClassifyVisibleEntry(TrackedScreen entry) {
		if (!entry.CanRender || !entry.IsVisibleFront) {
			return;
		}

		if (entry.DesiredBand <= ScreenLodBand.LiveView) {
			_liveCandidates.Add(entry);
		} else if (entry.DesiredBand <= ScreenLodBand.ProxyLoFade) {
			_proxyVisibleEntries.Add(entry);
		}
	}

	/// <summary>
	/// Evaluates visibility, distance LOD band, live pinning, frustum facing, and live-budget score for a screen.
	/// </summary>
	private static void EvaluateEntryState(
		TrackedScreen entry,
		Vector3 camPos,
		Vector3 camForward,
		float now,
		EffectiveLodSettings settings
	) {
		entry.DirtyImmediate = false;
		entry.InFadeRamp = false;

		if (!entry.CanRenderScreen()) {
			entry.CanRender = false;
			entry.IsVisibleFront = false;
			SetCulled(entry);
			return;
		}
		entry.CanRender = true;

		if (entry.IsHeldInLocalHand()) {
			ApplyHeldInHandState(entry);
			return;
		}

		if (entry.UsesConsoleSizeScale && now >= entry.NextScaleCheckTime) {
			entry.RefreshSizeScale(now);
		}

		Vector3 toScreen = entry.ScreenRect.position - camPos;
		float distSq = toScreen.sqrMagnitude;
		entry.LastDistSq = distSq;

		ScreenLodBand band = ScreenLodMath.ComputeLod(
			entry.GetProfile(),
			entry.CurrentLod,
			distSq,
			entry.LiveSizeScale,
			entry.PhysicalSizeScale,
			settings.DistanceMultiplier
		);
		entry.DesiredBand = band;

		if (band == ScreenLodBand.Culled) {
			entry.IsVisibleFront = false;
			entry.PinnedLive = false;
			SetCulled(entry);
			return;
		}

		bool pinned = IsPinnedLive(entry, distSq);
		entry.PinnedLive = pinned;

		if (!pinned && IsCulledByFacing(entry, toScreen, camForward, distSq)) {
			HideBackfacingEntry(entry);
			return;
		}

		entry.IsVisibleFront = true;
		if (band <= ScreenLodBand.LiveView) {
			entry.LiveScore = ComputeEntryLiveScore(entry, pinned, distSq, camForward, toScreen);
		}
	}

	/// <summary>Pins a handheld screen held in the local player's hand to <see cref="ScreenLodBand.InteractiveLive"/>.</summary>
	private static void ApplyHeldInHandState(TrackedScreen entry) {
		ScreenLodCapturePipeline.CancelWarmUp(entry);
		entry.LastDistSq = 0f;
		entry.DesiredBand = ScreenLodBand.InteractiveLive;
		entry.IsVisibleFront = true;
		entry.PinnedLive = true;
		entry.LiveScore = -2f;
	}

	/// <summary>Returns <c>true</c> when aim, UI focus, or a custom predicate pins <paramref name="entry"/> live.</summary>
	private static bool IsPinnedLive(TrackedScreen entry, float distSq) {
		return (ReferenceEquals(entry, _aimedEntry) && distSq <= InteractRaycastDistSq * 1.25f)
			|| entry.HasActiveUiSelection()
			|| entry.EvaluateCustomPinnedLive();
	}

	/// <summary>Returns <c>true</c> when a screen faces away from or sits behind the camera beyond turn grace.</summary>
	private static bool IsCulledByFacing(TrackedScreen entry, Vector3 toScreen, Vector3 camForward, float distSq) {
		bool facingCam = Vector3.Dot(entry.ScreenRect.forward, toScreen) > -0.15f;
		bool inFrontOfCam = Vector3.Dot(camForward, toScreen) > 0f || distSq <= NearTurnGraceDistSq;
		return !facingCam || !inFrontOfCam;
	}

	/// <summary>Hides both proxy and live canvas for a back-facing or behind-camera screen.</summary>
	private static void HideBackfacingEntry(TrackedScreen entry) {
		entry.IsVisibleFront = false;
		ScreenLodCapturePipeline.CancelWarmUp(entry);
		entry.Proxy.SetVisible(false);
		entry.SetLiveScreenActive(false);
		entry.UpdateRaycasterState(_aimedEntry, InteractRaycastDistSq);
	}

	/// <summary>Computes the live-budget priority score (lower is higher priority) for a front-facing live candidate.</summary>
	private static float ComputeEntryLiveScore(
		TrackedScreen entry,
		bool pinned,
		float distSq,
		Vector3 camForward,
		Vector3 toScreen
	) {
		if (pinned) {
			return -1f;
		}

		float dist = distSq > 0.0001f ? Mathf.Sqrt(distSq) : 0.01f;
		float viewAlignmentCos = Vector3.Dot(camForward, toScreen / dist);
		return ScreenLodMath.ComputeLiveScore(
			distSq,
			viewAlignmentCos,
			entry.LiveSizeScale,
			wasLive: entry.CurrentLod <= ScreenLodBand.LiveView
		);
	}

	/// <summary>
	/// Promotes the highest-priority live candidates within <see cref="EffectiveLodSettings.MaxLiveScreens"/> and
	/// demotes overflow candidates to the proxy queue.
	/// </summary>
	private static void ApplyLiveBudget(EffectiveLodSettings settings) {
		int count = _liveCandidates.Count;
		if (count == 0) return;

		int budget = settings.MaxLiveScreens;
		if (count <= budget) {
			for (int i = 0; i < count; i++) {
				TrackedScreen entry = _liveCandidates[i];
				ScreenLodCapturePipeline.CancelWarmUp(entry);
				ApplyLiveLod(entry, entry.DesiredBand);
			}
			return;
		}

		_liveCandidates.Sort(LiveScoreComparer.Instance);
		for (int i = 0; i < count; i++) {
			TrackedScreen entry = _liveCandidates[i];
			if (i < budget || entry.PinnedLive) {
				ScreenLodCapturePipeline.CancelWarmUp(entry);
				ApplyLiveLod(entry, entry.DesiredBand);
			} else {
				// Peripheral candidate exceeds live budget; demote to ProxyHi.
				_proxyVisibleEntries.Add(entry);
			}
		}
	}
}
