// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Assets.Scripts;
using UnityEngine;

namespace ScreenLod;

/// <summary>
/// Performs per-frame Hot/Cold LOD evaluation, facing culling, live-canvas budget enforcement,
/// and LOD band transitions for screens tracked by <see cref="ScreenLodManager"/>.
/// </summary>
internal static class ScreenLodEvaluator {
	// 1.5 m proximity grace so spinning around right at a console feels instantaneous.
	private const float NearTurnGraceDistSq = 2.25f;
	// Base radius within which screens stay in the per-frame Hot tier.
	private const float BaseHotZoneRadius = 26f;

	private static readonly List<TrackedScreen> LiveCandidates = new(64);
	private static readonly List<TrackedScreen> ProxyVisibleEntries = new(128);

	/// <summary>Clears scratch candidate buffers on disable or session teardown.</summary>
	internal static void ClearBuffers() {
		LiveCandidates.Clear();
		ProxyVisibleEntries.Clear();
	}

	/// <summary>
	/// Evaluates tiered LOD states, enforces the Live Canvas Budget, and schedules two-phase proxy captures.
	/// </summary>
	internal static void TickLateUpdate(ref Vector3 lastCamPos, ref int coldPhase) {
		EffectiveLodSettings settings = ScreenLodConfig.Current;
		List<TrackedScreen> tracked = ScreenLodManager.TrackedList;
		if (GameManager.IsBatchMode || !settings.Enabled || tracked.Count == 0) {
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
		TrackedScreen aimedEntry = ScreenLodManager.AimedEntry;
		ScreenLodCapturePipeline.FinaliseCompletedWarmUps(settings, now);
		SweepTrackedEntries(tracked, aimedEntry, camPos, camTf.forward, camMoved, now, settings, ref coldPhase);
		ApplyLiveBudget(aimedEntry, settings);
		ScreenLodCapturePipeline.ProcessVisibleProxiesAndScheduleCaptures(
			ProxyVisibleEntries,
			LiveCandidates.Count,
			aimedEntry,
			ScreenLodManager.InteractRaycastDistSq,
			settings,
			now
		);
	}

	/// <summary>Transitions <paramref name="entry"/> to a live canvas band and frees any allocated snapshot proxy.</summary>
	internal static void ApplyLiveLod(TrackedScreen entry, ScreenLodBand lod, TrackedScreen aimedEntry) {
		ScreenLodCapturePipeline.CancelWarmUp(entry);
		entry.CurrentLod = lod;
		entry.SetLiveScreenActive(true);
		ScreenProxyRenderer.HideAndRelease(entry.Proxy);
		entry.DesiredProxyResolution = 0;
		entry.HasFingerprint = false;
		entry.BackoffStep = 0;
		entry.UpdateRaycasterState(aimedEntry, ScreenLodManager.InteractRaycastDistSq);
	}

	/// <summary>Disables both the live canvas and proxy for <paramref name="entry"/> and releases its proxy texture.</summary>
	internal static void SetCulled(TrackedScreen entry, TrackedScreen aimedEntry) {
		ScreenLodCapturePipeline.CancelWarmUp(entry);
		entry.CurrentLod = ScreenLodBand.Culled;
		entry.SetLiveScreenActive(false);
		ScreenProxyRenderer.HideAndRelease(entry.Proxy);
		entry.DesiredProxyResolution = 0;
		entry.HasFingerprint = false;
		entry.BackoffStep = 0;
		entry.UpdateRaycasterState(aimedEntry, ScreenLodManager.InteractRaycastDistSq);
	}

	/// <summary>
	/// Sweeps tracked entries, evaluating Hot entries every frame and distant Cold entries in time-sliced batches.
	/// </summary>
	private static void SweepTrackedEntries(
		List<TrackedScreen> tracked,
		TrackedScreen aimedEntry,
		Vector3 camPos,
		Vector3 camForward,
		bool camMoved,
		float now,
		EffectiveLodSettings settings,
		ref int coldPhase
	) {
		LiveCandidates.Clear();
		ProxyVisibleEntries.Clear();

		float distMult = settings.DistanceMultiplier;
		float hotZoneDistSq = (BaseHotZoneRadius * distMult) * (BaseHotZoneRadius * distMult);
		int coldStride = Mathf.Clamp(tracked.Count / 48, 1, 8);
		coldPhase = (coldPhase + 1) % coldStride;

		for (int i = tracked.Count - 1; i >= 0; i--) {
			TrackedScreen entry = tracked[i];
			if (!entry.IsValidForEvaluation) {
				ScreenLodManager.RemoveTrackedAt(i);
				continue;
			}

			if (IsHotEntry(entry, aimedEntry, coldStride, hotZoneDistSq, camMoved) || (i % coldStride) == coldPhase) {
				EvaluateEntryState(entry, aimedEntry, camPos, camForward, now, settings);
			}

			ClassifyVisibleEntry(entry);
		}
	}

	/// <summary>Returns <c>true</c> when <paramref name="entry"/> belongs to the per-frame Hot evaluation tier.</summary>
	private static bool IsHotEntry(TrackedScreen entry, TrackedScreen aimedEntry, int coldStride, float hotZoneDistSq, bool camMoved) {
		return coldStride == 1
			|| entry.DirtyImmediate
			|| entry.CurrentLod <= ScreenLodBand.LiveView
			|| entry.DesiredBand <= ScreenLodBand.LiveView
			|| entry.IsWarmingUp
			|| ReferenceEquals(entry, aimedEntry)
			|| entry.LastDistSq <= hotZoneDistSq
			|| (entry.InFadeRamp && camMoved);
	}

	/// <summary>Routes a front-facing renderable entry into the live-budget or visible-proxy queue.</summary>
	private static void ClassifyVisibleEntry(TrackedScreen entry) {
		if (!entry.CanRender || !entry.IsVisibleFront) {
			return;
		}

		if (entry.DesiredBand <= ScreenLodBand.LiveView) {
			LiveCandidates.Add(entry);
		} else if (entry.DesiredBand <= ScreenLodBand.ProxyLoFade) {
			ProxyVisibleEntries.Add(entry);
		}
	}

	/// <summary>
	/// Evaluates visibility, distance LOD band, live pinning, frustum facing, and live-budget score for a screen.
	/// </summary>
	private static void EvaluateEntryState(
		TrackedScreen entry,
		TrackedScreen aimedEntry,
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
			SetCulled(entry, aimedEntry);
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

		bool pinned = IsPinnedLive(entry, aimedEntry, distSq);
		entry.PinnedLive = pinned;

		ScreenLodBand band = pinned
			? ScreenLodBand.InteractiveLive
			: ScreenLodMath.ComputeLod(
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
			SetCulled(entry, aimedEntry);
			return;
		}

		if (!pinned && IsCulledByFacing(entry, toScreen, camForward, distSq)) {
			HideBackfacingEntry(entry, aimedEntry);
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
	private static bool IsPinnedLive(TrackedScreen entry, TrackedScreen aimedEntry, float distSq) {
		return (ReferenceEquals(entry, aimedEntry) && distSq <= ScreenLodManager.InteractRaycastDistSq * 1.25f)
			|| entry.HasActiveUiSelection()
			|| entry.EvaluateCustomPinnedLive();
	}

	/// <summary>Returns <c>true</c> when a screen faces away from or sits behind the camera beyond turn grace.</summary>
	private static bool IsCulledByFacing(TrackedScreen entry, Vector3 toScreen, Vector3 camForward, float distSq) {
		bool facingCam = ScreenLodMath.IsFacingCamera(Vector3.Dot(entry.ScreenRect.forward, toScreen), distSq);
		bool inFrontOfCam = Vector3.Dot(camForward, toScreen) > 0f || distSq <= NearTurnGraceDistSq;
		return !facingCam || !inFrontOfCam;
	}

	/// <summary>Hides both proxy and live canvas for a back-facing or behind-camera screen.</summary>
	private static void HideBackfacingEntry(TrackedScreen entry, TrackedScreen aimedEntry) {
		entry.IsVisibleFront = false;
		ScreenLodCapturePipeline.CancelWarmUp(entry);
		entry.Proxy.SetVisible(false);
		entry.SetLiveScreenActive(false);
		entry.UpdateRaycasterState(aimedEntry, ScreenLodManager.InteractRaycastDistSq);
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
	private static void ApplyLiveBudget(TrackedScreen aimedEntry, EffectiveLodSettings settings) {
		int count = LiveCandidates.Count;
		if (count == 0) return;

		int budget = settings.MaxLiveScreens;
		if (count <= budget) {
			for (int i = 0; i < count; i++) {
				TrackedScreen entry = LiveCandidates[i];
				ApplyLiveLod(entry, entry.DesiredBand, aimedEntry);
			}
			return;
		}

		LiveCandidates.Sort(LiveScoreComparer.Instance);
		for (int i = 0; i < count; i++) {
			TrackedScreen entry = LiveCandidates[i];
			if (i < budget || entry.PinnedLive) {
				ApplyLiveLod(entry, entry.DesiredBand, aimedEntry);
			} else {
				// Peripheral candidate exceeds live budget; demote to ProxyHi.
				ProxyVisibleEntries.Add(entry);
			}
		}
	}
}
