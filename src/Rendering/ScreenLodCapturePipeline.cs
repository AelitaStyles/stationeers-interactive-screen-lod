// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Assets.Scripts;
using Stationeers.ModKit;
using UnityEngine;

namespace ScreenLod;

/// <summary>
/// Manages two-phase deferred proxy captures via <see cref="Camera.onPostRender"/>, warm-up tracking,
/// adaptive refresh backoff, and proxy quad synchronisation.
/// </summary>
internal static class ScreenLodCapturePipeline {
	private static readonly List<TrackedScreen> _firstCaptureCandidates = new(32);
	private static readonly List<TrackedScreen> _periodicCaptureCandidates = new(64);
	private static readonly List<TrackedScreen> _activeWarmUps = new(8);

	private static Camera _frameMainCamera;
	private static bool _isCapturingInPostRender;

	/// <summary>Subscribes to <see cref="Camera.onPostRender"/> for two-phase proxy capture.</summary>
	public static void SubscribePostRender() {
		Camera.onPostRender -= OnCameraPostRender;
		Camera.onPostRender += OnCameraPostRender;
	}

	/// <summary>Unsubscribes from <see cref="Camera.onPostRender"/> and clears the active frame camera.</summary>
	public static void UnsubscribePostRender() {
		Camera.onPostRender -= OnCameraPostRender;
		_frameMainCamera = null;
	}

	/// <summary>Sets the active main camera for the current frame's post-render capture pass.</summary>
	public static void SetFrameCamera(Camera cam) {
		_frameMainCamera = cam;
	}

	/// <summary>Clears all queued warm-up and capture candidate buffers.</summary>
	public static void Clear(bool clearCamera) {
		_activeWarmUps.Clear();
		_firstCaptureCandidates.Clear();
		_periodicCaptureCandidates.Clear();
		if (clearCamera) {
			_frameMainCamera = null;
		}
	}

	/// <summary>
	/// Wakes a screen for two-phase proxy capture (same-frame if already live, otherwise next frame after layout).
	/// </summary>
	public static void StartWarmUp(TrackedScreen entry) {
		if (entry.WarmUp != WarmUpStage.None) return;

		bool alreadyLiveAndReady = entry.ScreenObject != null
			&& entry.ScreenObject.activeInHierarchy
			&& (entry.Computer == null || entry.Computer._humanInZone);

		entry.SetLiveScreenActive(true);
		int frame = Time.frameCount;
		entry.WarmUp = WarmUpStage.AwaitingPostRender;

		if (alreadyLiveAndReady) {
			// Screen already ran Update() this frame -> capture in this frame's Camera.onPostRender with zero delay.
			entry.WarmUpReadyFrame = frame;
		} else {
			// Hide stale proxy quad for 1 frame while the woken screen runs Update() + standard Canvas rebuild.
			entry.Proxy.SetVisible(false);
			entry.WarmUpReadyFrame = frame + 1;
		}

		_activeWarmUps.Add(entry);
	}

	/// <summary>Cancels any pending warm-up capture for <paramref name="entry"/>.</summary>
	public static void CancelWarmUp(TrackedScreen entry) {
		if (entry.WarmUp == WarmUpStage.None) return;
		entry.WarmUp = WarmUpStage.None;
		_activeWarmUps.Remove(entry);
	}

	/// <summary>
	/// Drains completed (or timed-out) warm-up captures and schedules each screen's next proxy refresh.
	/// </summary>
	public static void FinaliseCompletedWarmUps(EffectiveLodSettings settings, float now) {
		if (_activeWarmUps.Count == 0) return;

		int frame = Time.frameCount;
		for (int i = _activeWarmUps.Count - 1; i >= 0; i--) {
			ProcessWarmUpEntryAt(i, frame, settings, now);
		}
	}

	/// <summary>
	/// Updates visible proxy quads and starts two-phase warm-up captures within the per-frame capture budget.
	/// </summary>
	public static void ProcessVisibleProxiesAndScheduleCaptures(
		List<TrackedScreen> proxyVisibleEntries,
		int liveCandidateCount,
		TrackedScreen aimedEntry,
		float interactRaycastDistSq,
		EffectiveLodSettings settings,
		float now
	) {
		int count = proxyVisibleEntries.Count;
		if (count == 0) return;

		_firstCaptureCandidates.Clear();
		_periodicCaptureCandidates.Clear();

		for (int i = 0; i < count; i++) {
			ProcessVisibleProxyEntry(proxyVisibleEntries[i], liveCandidateCount, aimedEntry, interactRaycastDistSq, settings, now);
		}

		int availableSlots = settings.MaxCapturesPerFrame - _activeWarmUps.Count;
		availableSlots = ScheduleWarmUpBatch(_firstCaptureCandidates, DistSqComparer.Instance, availableSlots);
		ScheduleWarmUpBatch(_periodicCaptureCandidates, RefreshTimeComparer.Instance, availableSlots);
	}

	/// <summary>
	/// Captures warmed-up screens immediately after <see cref="Camera.main"/> finishes rendering the frame,
	/// when <c>Update()</c> and Unity's batched <c>willRenderCanvases</c> pass have already completed cleanly.
	/// </summary>
	private static void OnCameraPostRender(Camera cam) {
		if (_isCapturingInPostRender
			|| GameManager.IsBatchMode
			|| _activeWarmUps.Count == 0
			|| cam == null
			|| !ReferenceEquals(cam, _frameMainCamera)) {
			return;
		}

		int frame = Time.frameCount;
		EffectiveLodSettings settings = ScreenLodConfig.Current;
		_isCapturingInPostRender = true;
		try {
			for (int i = 0; i < _activeWarmUps.Count; i++) {
				TrackedScreen entry = _activeWarmUps[i];
				if (entry.WarmUp != WarmUpStage.AwaitingPostRender || frame < entry.WarmUpReadyFrame) {
					continue;
				}

				ExecuteWarmUpCapture(entry, settings);
			}
		} finally {
			_isCapturingInPostRender = false;
		}
	}

	/// <summary>
	/// Fingerprints and captures a warmed-up screen into its proxy texture, advancing adaptive backoff when unchanged.
	/// </summary>
	private static void ExecuteWarmUpCapture(TrackedScreen entry, EffectiveLodSettings settings) {
		if (!CanCaptureWarmUpEntry(entry)) {
			entry.WarmUp = WarmUpStage.Completed;
			return;
		}

		int desiredRes = entry.PendingCaptureResolution;
		uint fingerprint = ScreenUiFingerprint.Compute(entry.ScreenObject, entry.Owner);

		if (ShouldSkipIdenticalCapture(entry, desiredRes, fingerprint)) {
			AdvanceBackoff(entry, settings);
			entry.WarmUp = WarmUpStage.Completed;
			return;
		}

		RectTransform captureRect = entry.ResolveCaptureRect();
		if (ScreenProxyRenderer.CapturePrepared(entry.Proxy, entry.Owner, entry.ScreenRect, captureRect, entry.ScreenObject, desiredRes)) {
			entry.DesiredProxyResolution = desiredRes;
			entry.LastFingerprint = fingerprint;
			entry.HasFingerprint = true;
			entry.BackoffStep = 0;
		} else {
			entry.HasFingerprint = false;
		}

		entry.WarmUp = WarmUpStage.Completed;
	}

	/// <summary>Returns <c>true</c> when a warmed-up entry is still alive and active in the scene hierarchy.</summary>
	private static bool CanCaptureWarmUpEntry(TrackedScreen entry) {
		return entry.IsValidForEvaluation && entry.ScreenObject.activeInHierarchy;
	}

	/// <summary>Returns <c>true</c> when the proxy texture already matches the desired resolution and UI fingerprint.</summary>
	private static bool ShouldSkipIdenticalCapture(TrackedScreen entry, int desiredRes, uint fingerprint) {
		return entry.Proxy.HasValidTexture
			&& entry.DesiredProxyResolution == desiredRes
			&& entry.HasFingerprint
			&& fingerprint == entry.LastFingerprint;
	}

	/// <summary>Advances the adaptive refresh backoff counter up to the configured maximum step.</summary>
	private static void AdvanceBackoff(TrackedScreen entry, EffectiveLodSettings settings) {
		if (settings.AdaptiveRefreshBackoff && entry.BackoffStep < ScreenLodMath.AdaptiveBackoffMultipliers.Length - 1) {
			entry.BackoffStep++;
		}
	}

	/// <summary>
	/// Finalises a single warm-up entry if completed or timed out, removing it from <see cref="_activeWarmUps"/>.
	/// </summary>
	private static void ProcessWarmUpEntryAt(int index, int frame, EffectiveLodSettings settings, float now) {
		TrackedScreen entry = _activeWarmUps[index];
		if (entry.WarmUp == WarmUpStage.None) {
			_activeWarmUps.RemoveAt(index);
			return;
		}

		// Fallback if Camera.main was replaced or skipped onPostRender for >=2 frames.
		if (entry.WarmUp == WarmUpStage.AwaitingPostRender && frame - entry.WarmUpReadyFrame >= 2) {
			ExecuteWarmUpCapture(entry, settings);
		}

		if (entry.WarmUp != WarmUpStage.Completed) {
			return;
		}

		entry.WarmUp = WarmUpStage.None;
		entry.DirtyImmediate = true;
		_activeWarmUps.RemoveAt(index);

		if (entry.Owner.IsAlive()) {
			entry.NextRefreshTime = ComputeNextRefreshTime(entry, settings, now);
		}
	}

	/// <summary>Computes the next scheduled proxy refresh timestamp after a warm-up cycle completes.</summary>
	private static float ComputeNextRefreshTime(TrackedScreen entry, EffectiveLodSettings settings, float now) {
		if (!entry.Proxy.HasValidTexture) {
			return now + 1.0f;
		}

		LodProfile profile = entry.GetProfile();
		float baseInterval = entry.CurrentLod == ScreenLodBand.ProxyLoFade
			? ScreenLodMath.ProxyLoRefreshSeconds
			: profile.ProxyHiRefreshSeconds;
		float interval = ScreenLodMath.ComputeNextRefreshDelay(
			baseInterval,
			settings.AdaptiveRefreshBackoff,
			entry.CurrentLod,
			entry.BackoffStep,
			entry.EventDriven
		);
		return float.IsPositiveInfinity(interval) ? float.PositiveInfinity : now + interval;
	}

	/// <summary>
	/// Evaluates a single visible proxy entry, queueing capture work and syncing its proxy quad when ready.
	/// </summary>
	private static void ProcessVisibleProxyEntry(
		TrackedScreen entry,
		int liveCandidateCount,
		TrackedScreen aimedEntry,
		float interactRaycastDistSq,
		EffectiveLodSettings settings,
		float now
	) {
		ScreenLodBand targetLod = entry.DesiredBand <= ScreenLodBand.LiveView ? ScreenLodBand.ProxyHi : entry.DesiredBand;
		LodProfile profile = entry.GetProfile();

		int desiredRes = ScreenLodMath.ComputeDesiredProxyResolution(
			entry.UsesConsoleSizeScale,
			entry.PhysicalSizeScale,
			profile,
			targetLod,
			settings
		);

		QueueCaptureCandidateIfDue(entry, desiredRes, now);

		if (entry.WarmUp != WarmUpStage.None) {
			entry.CurrentLod = targetLod;
			entry.UpdateRaycasterState(aimedEntry, interactRaycastDistSq);
			return;
		}

		RectTransform captureRect = entry.ResolveCaptureRect();
		if (entry.Proxy.HasValidTexture && !entry.Proxy.IsReady) {
			ScreenProxyQuad.EnsureProxyObjects(entry.Proxy, entry.Owner, entry.ScreenRect, captureRect, entry.ScreenObject);
		}

		if (!entry.Proxy.IsReady) {
			HandleUncapturedProxyEntry(entry, targetLod, liveCandidateCount, aimedEntry, interactRaycastDistSq, settings);
			return;
		}

		float alpha = ComputeProxyAlpha(entry, profile, targetLod, settings.DistanceMultiplier);
		ScreenProxyQuad.SyncAndShow(entry.Proxy, captureRect, alpha);
		entry.CurrentLod = targetLod;
		entry.SetLiveScreenActive(false);
		entry.UpdateRaycasterState(aimedEntry, interactRaycastDistSq);
	}

	/// <summary>Queues <paramref name="entry"/> into first-capture or periodic-refresh lists when idle and due.</summary>
	private static void QueueCaptureCandidateIfDue(TrackedScreen entry, int desiredRes, float now) {
		if (entry.WarmUp != WarmUpStage.None) {
			return;
		}

		if (!entry.Proxy.HasValidTexture) {
			if (now >= entry.NextRefreshTime) {
				entry.PendingCaptureResolution = desiredRes;
				_firstCaptureCandidates.Add(entry);
			}
			return;
		}

		if (entry.DesiredProxyResolution != desiredRes) {
			entry.PendingCaptureResolution = desiredRes;
			_firstCaptureCandidates.Add(entry);
		} else if (now >= entry.NextRefreshTime) {
			entry.PendingCaptureResolution = desiredRes;
			_periodicCaptureCandidates.Add(entry);
		}
	}

	/// <summary>Maintains stable visibility for a proxy-band screen awaiting its first snapshot texture.</summary>
	private static void HandleUncapturedProxyEntry(
		TrackedScreen entry,
		ScreenLodBand targetLod,
		int liveCandidateCount,
		TrackedScreen aimedEntry,
		float interactRaycastDistSq,
		EffectiveLodSettings settings
	) {
		entry.CurrentLod = targetLod;
		// Keep already-live screens visible until their immediate snapshot completes; keep dormant screens off
		// when live budget is saturated so entering a dense base does not pop 100 canvases on at once.
		if (liveCandidateCount >= settings.MaxLiveScreens && entry.ScreenObject != null && !entry.ScreenObject.activeSelf) {
			entry.SetLiveScreenActive(false);
		}
		entry.UpdateRaycasterState(aimedEntry, interactRaycastDistSq);
	}

	/// <summary>Computes proxy opacity for <paramref name="targetLod"/>, marking <see cref="TrackedScreen.InFadeRamp"/> when fading.</summary>
	private static float ComputeProxyAlpha(TrackedScreen entry, LodProfile profile, ScreenLodBand targetLod, float distMult) {
		if (targetLod != ScreenLodBand.ProxyLoFade) {
			return 1f;
		}

		float scale = entry.PhysicalSizeScale * distMult;
		float fadeStart = profile.Lod3FadeStart * scale;
		float fadeEnd = profile.Lod3End * scale;
		if (entry.LastDistSq <= fadeStart * fadeStart) {
			return 1f;
		}

		entry.InFadeRamp = true;
		return ScreenLodMath.ComputeFadeAlpha(entry.LastDistSq, fadeStart, fadeEnd);
	}

	/// <summary>Sorts a candidate batch and starts up to <paramref name="availableSlots"/> warm-up captures.</summary>
	private static int ScheduleWarmUpBatch(List<TrackedScreen> candidates, IComparer<TrackedScreen> comparer, int availableSlots) {
		if (availableSlots <= 0 || candidates.Count == 0) {
			return availableSlots;
		}

		if (candidates.Count > 1) {
			candidates.Sort(comparer);
		}
		for (int i = 0; i < candidates.Count && availableSlots > 0; i++) {
			StartWarmUp(candidates[i]);
			availableSlots--;
		}
		return availableSlots;
	}
}
