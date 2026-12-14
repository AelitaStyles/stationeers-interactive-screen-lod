// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using Assets.Scripts;
using Stationeers.ModKit;
using UnityEngine;

namespace ScreenLod;

/// <summary>
/// Frame evaluation, live-canvas budget enforcement, and two-phase proxy capture pipeline for
/// <see cref="ScreenLodManager"/>.
/// </summary>
internal sealed partial class ScreenLodManager {
	private void OnEnable() {
		Camera.onPostRender -= OnCameraPostRender;
		Camera.onPostRender += OnCameraPostRender;
	}

	private void OnDisable() {
		Camera.onPostRender -= OnCameraPostRender;
		_frameMainCamera = null;
	}

	private void OnDestroy() {
		Camera.onPostRender -= OnCameraPostRender;
		if (_instance == this) {
			_instance = null;
			CleanupAllTracked();
		}
	}

	/// <summary>
	/// Evaluates tiered LOD states, enforces the Live Canvas Budget, and schedules two-phase proxy captures.
	/// </summary>
	private void LateUpdate() {
		EffectiveLodSettings settings = ScreenLodConfig.Current;
		if (GameManager.IsBatchMode || !settings.Enabled || _trackedList.Count == 0) {
			return;
		}

		Camera mainCam = Camera.main;
		if (mainCam == null) {
			_frameMainCamera = null;
			return;
		}
		_frameMainCamera = mainCam;

		Transform camTf = mainCam.transform;
		Vector3 camPos = camTf.position;
		Vector3 camForward = camTf.forward;
		bool camMoved = (camPos - _lastCamPos).sqrMagnitude > 0.0025f;
		if (camMoved) {
			_lastCamPos = camPos;
		}

		float now = Time.unscaledTime;
		float distMult = settings.DistanceMultiplier;
		float hotZoneDistSq = (BaseHotZoneRadius * distMult) * (BaseHotZoneRadius * distMult);

		// 1. Finalise any warm-up captures completed in Camera.onPostRender (or timed-out fallbacks).
		FinaliseCompletedWarmUps(settings, now);

		_liveCandidates.Clear();
		_proxyVisibleEntries.Clear();

		int coldStride = Mathf.Clamp(_trackedList.Count / 48, 1, 8);
		_coldPhase = (_coldPhase + 1) % coldStride;

		// 2. Sweep tracked entries: Hot entries run every frame; distant Cold entries run in 1/coldStride slices.
		for (int i = _trackedList.Count - 1; i >= 0; i--) {
			TrackedScreen entry = _trackedList[i];
			if (!entry.Owner.IsAlive() || entry.ScreenRect == null || entry.ScreenObject == null) {
				RemoveTrackedAt(i);
				continue;
			}

			bool isHot = coldStride == 1
				|| entry.DirtyImmediate
				|| entry.CurrentLod <= ScreenLodBand.LiveView
				|| entry.DesiredBand <= ScreenLodBand.LiveView
				|| entry.WarmUp != WarmUpStage.None
				|| ReferenceEquals(entry, _aimedEntry)
				|| entry.LastDistSq <= hotZoneDistSq
				|| (entry.InFadeRamp && camMoved);

			if (isHot || (i % coldStride) == _coldPhase) {
				EvaluateEntryState(entry, camPos, camForward, now, settings);
			}

			if (!entry.CanRender || !entry.IsVisibleFront) {
				continue;
			}

			if (entry.DesiredBand <= ScreenLodBand.LiveView) {
				_liveCandidates.Add(entry);
			} else if (entry.DesiredBand <= ScreenLodBand.ProxyLoFade) {
				_proxyVisibleEntries.Add(entry);
			}
		}

		// 3. Enforce Live Canvas Budget across front-facing LOD0/LOD1 candidates.
		ApplyLiveBudget(settings);

		// 4. Sync proxy quads and schedule Priority 1 (first/resize) & Priority 2 (periodic) two-phase captures.
		ProcessVisibleProxiesAndScheduleCaptures(settings, now);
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

	private static void ExecuteWarmUpCapture(TrackedScreen entry, EffectiveLodSettings settings) {
		if (!entry.Owner.IsAlive()
			|| entry.ScreenRect == null
			|| entry.ScreenObject == null
			|| !entry.ScreenObject.activeInHierarchy) {
			entry.WarmUp = WarmUpStage.Completed;
			return;
		}

		int desiredRes = entry.PendingCaptureResolution;
		uint fingerprint = ScreenProxyRenderer.ComputeUiFingerprint(entry.ScreenObject, entry.Owner);

		bool canSkipRender = entry.Proxy.HasValidTexture
			&& entry.DesiredProxyResolution == desiredRes
			&& entry.HasFingerprint
			&& fingerprint == entry.LastFingerprint;

		if (canSkipRender) {
			if (settings.AdaptiveRefreshBackoff && entry.BackoffStep < ScreenLodMath.AdaptiveBackoffMultipliers.Length - 1) {
				entry.BackoffStep++;
			}
			entry.WarmUp = WarmUpStage.Completed;
			return;
		}

		if (ScreenProxyRenderer.CapturePrepared(entry.Proxy, entry.Owner, entry.ScreenRect, entry.ScreenObject, desiredRes)) {
			entry.DesiredProxyResolution = desiredRes;
			entry.LastFingerprint = fingerprint;
			entry.HasFingerprint = true;
			entry.BackoffStep = 0;
		} else {
			entry.HasFingerprint = false;
		}

		entry.WarmUp = WarmUpStage.Completed;
	}

	private static void FinaliseCompletedWarmUps(EffectiveLodSettings settings, float now) {
		if (_activeWarmUps.Count == 0) return;

		int frame = Time.frameCount;
		for (int i = _activeWarmUps.Count - 1; i >= 0; i--) {
			TrackedScreen entry = _activeWarmUps[i];
			if (entry.WarmUp == WarmUpStage.None) {
				_activeWarmUps.RemoveAt(i);
				continue;
			}

			// Fallback if Camera.main was replaced or skipped onPostRender for >2 frames.
			if (entry.WarmUp == WarmUpStage.AwaitingPostRender && frame - entry.WarmUpReadyFrame >= 2) {
				ExecuteWarmUpCapture(entry, settings);
			}

			if (entry.WarmUp != WarmUpStage.Completed) {
				continue;
			}

			entry.WarmUp = WarmUpStage.None;
			_activeWarmUps.RemoveAt(i);

			if (!entry.Owner.IsAlive()) {
				continue;
			}

			LodProfile profile = GetProfile(entry);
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

			entry.NextRefreshTime = entry.Proxy.HasValidTexture
				? (float.IsPositiveInfinity(interval) ? float.PositiveInfinity : now + interval)
				: now + 1.0f;
		}
	}

	private static void EvaluateEntryState(
		TrackedScreen entry,
		Vector3 camPos,
		Vector3 camForward,
		float now,
		EffectiveLodSettings settings
	) {
		entry.DirtyImmediate = false;
		entry.InFadeRamp = false;

		if (!CanRenderScreen(entry)) {
			entry.CanRender = false;
			entry.IsVisibleFront = false;
			SetCulled(entry);
			return;
		}
		entry.CanRender = true;

		if (IsHeldInLocalHand(entry)) {
			CancelWarmUp(entry);
			entry.LastDistSq = 0f;
			entry.DesiredBand = ScreenLodBand.InteractiveLive;
			entry.IsVisibleFront = true;
			entry.PinnedLive = true;
			entry.LiveScore = -2f;
			return;
		}

		if ((entry.Computer != null || (entry.IsCustom && entry.CustomProfileKind == (int)ScreenLodCustomProfile.Console))
			&& now >= entry.NextScaleCheckTime) {
			entry.PhysicalSizeScale = ComputeSizeScale(entry.ScreenRect);
			entry.LiveSizeScale = ScreenLodMath.ComputeLiveSizeScale(entry.PhysicalSizeScale);
			entry.NextScaleCheckTime = now + SizeScaleRecheckSeconds;
		}

		LodProfile profile = GetProfile(entry);
		Vector3 toScreen = entry.ScreenRect.position - camPos;
		float distSq = toScreen.sqrMagnitude;
		entry.LastDistSq = distSq;

		ScreenLodBand band = ScreenLodMath.ComputeLod(
			profile,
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

		bool pinned = (ReferenceEquals(entry, _aimedEntry) && distSq <= InteractRaycastDistSq * 1.25f)
			|| HasActiveUiSelection(entry)
			|| (entry.IsCustom && entry.CustomIsPinnedLive != null && entry.CustomIsPinnedLive());
		entry.PinnedLive = pinned;

		if (!pinned) {
			bool facingCam = Vector3.Dot(entry.ScreenRect.forward, toScreen) > -0.15f;
			bool inFrontOfCam = Vector3.Dot(camForward, toScreen) > 0f || distSq <= NearTurnGraceDistSq;
			if (!facingCam || !inFrontOfCam) {
				entry.IsVisibleFront = false;
				CancelWarmUp(entry);
				entry.Proxy.SetVisible(false);
				SetLiveScreenActive(entry, false);
				UpdateRaycasterState(entry);
				return;
			}
		}

		entry.IsVisibleFront = true;

		if (band <= ScreenLodBand.LiveView) {
			if (pinned) {
				entry.LiveScore = -1f;
			} else {
				float invDist = distSq > 0.0001f ? Mathf.Sqrt(distSq) : 0.01f;
				float viewAlignmentCos = Vector3.Dot(camForward, toScreen / invDist);
				entry.LiveScore = ScreenLodMath.ComputeLiveScore(
					distSq,
					viewAlignmentCos,
					entry.LiveSizeScale,
					wasLive: entry.CurrentLod <= ScreenLodBand.LiveView
				);
			}
		}
	}

	private static void ApplyLiveBudget(EffectiveLodSettings settings) {
		int count = _liveCandidates.Count;
		if (count == 0) return;

		int budget = settings.MaxLiveScreens;
		if (count <= budget) {
			for (int i = 0; i < count; i++) {
				TrackedScreen entry = _liveCandidates[i];
				CancelWarmUp(entry);
				ApplyLiveLod(entry, entry.DesiredBand);
			}
			return;
		}

		_liveCandidates.Sort(LiveScoreComparer.Instance);
		for (int i = 0; i < count; i++) {
			TrackedScreen entry = _liveCandidates[i];
			if (i < budget || entry.PinnedLive) {
				CancelWarmUp(entry);
				ApplyLiveLod(entry, entry.DesiredBand);
			} else {
				// Peripheral candidate exceeds live budget; demote to ProxyHi.
				_proxyVisibleEntries.Add(entry);
			}
		}
	}

	private static void ProcessVisibleProxiesAndScheduleCaptures(EffectiveLodSettings settings, float now) {
		int count = _proxyVisibleEntries.Count;
		if (count == 0) return;

		_firstCaptureCandidates.Clear();
		_periodicCaptureCandidates.Clear();

		float distMult = settings.DistanceMultiplier;

		for (int i = 0; i < count; i++) {
			TrackedScreen entry = _proxyVisibleEntries[i];
			ScreenLodBand targetLod = entry.DesiredBand <= ScreenLodBand.LiveView ? ScreenLodBand.ProxyHi : entry.DesiredBand;
			LodProfile profile = GetProfile(entry);

			int desiredRes = ScreenLodMath.ComputeDesiredProxyResolution(
				entry.Computer != null || (entry.IsCustom && entry.CustomProfileKind == (int)ScreenLodCustomProfile.Console),
				entry.PhysicalSizeScale,
				profile,
				targetLod,
				settings
			);

			if (entry.WarmUp == WarmUpStage.None) {
				bool needsFirstOrResize = !entry.Proxy.HasValidTexture || entry.DesiredProxyResolution != desiredRes;
				if (needsFirstOrResize) {
					entry.PendingCaptureResolution = desiredRes;
					_firstCaptureCandidates.Add(entry);
				} else if (now >= entry.NextRefreshTime) {
					entry.PendingCaptureResolution = desiredRes;
					_periodicCaptureCandidates.Add(entry);
				}
			}

			if (entry.WarmUp != WarmUpStage.None) {
				entry.CurrentLod = targetLod;
				UpdateRaycasterState(entry);
				continue;
			}

			if (!entry.Proxy.HasValidTexture) {
				entry.CurrentLod = targetLod;
				// Keep already-live screens visible until their immediate snapshot completes; keep dormant screens off
				// when live budget is saturated so entering a dense base does not pop 100 canvases on at once.
				if (_liveCandidates.Count >= settings.MaxLiveScreens && entry.ScreenObject != null && !entry.ScreenObject.activeSelf) {
					SetLiveScreenActive(entry, false);
				}
				UpdateRaycasterState(entry);
				continue;
			}

			float alpha = 1f;
			if (targetLod == ScreenLodBand.ProxyLoFade) {
				float scale = entry.PhysicalSizeScale * distMult;
				float fadeStart = profile.Lod3FadeStart * scale;
				float fadeEnd = profile.Lod3End * scale;
				if (entry.LastDistSq > fadeStart * fadeStart) {
					entry.InFadeRamp = true;
					alpha = ScreenLodMath.ComputeFadeAlpha(entry.LastDistSq, fadeStart, fadeEnd);
				}
			}

			ScreenProxyRenderer.SyncAndShow(entry.Proxy, entry.ScreenRect, alpha);
			entry.CurrentLod = targetLod;
			SetLiveScreenActive(entry, false);
			UpdateRaycasterState(entry);
		}

		int availableSlots = settings.MaxCapturesPerFrame - _activeWarmUps.Count;
		if (availableSlots <= 0) {
			return;
		}

		if (_firstCaptureCandidates.Count > 1) {
			_firstCaptureCandidates.Sort(DistSqComparer.Instance);
		}
		for (int i = 0; i < _firstCaptureCandidates.Count && availableSlots > 0; i++) {
			StartWarmUp(_firstCaptureCandidates[i]);
			availableSlots--;
		}

		if (availableSlots <= 0 || _periodicCaptureCandidates.Count == 0) {
			return;
		}

		if (_periodicCaptureCandidates.Count > 1) {
			_periodicCaptureCandidates.Sort(RefreshTimeComparer.Instance);
		}
		for (int i = 0; i < _periodicCaptureCandidates.Count && availableSlots > 0; i++) {
			StartWarmUp(_periodicCaptureCandidates[i]);
			availableSlots--;
		}
	}
}
