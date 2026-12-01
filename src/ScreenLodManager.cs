// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Assets.Scripts;
using Assets.Scripts.Inventory;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Electrical;
using Assets.Scripts.Objects.Items;
using Stationeers.ModKit;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace ScreenLod;

/// <summary>
/// Centralised multi-LOD visibility, live-canvas budgeter, aim-gated raycaster controller, and
/// two-phase snapshot-proxy scheduler for all in-world <see cref="Computer"/>,
/// <see cref="Assets.Scripts.Objects.Electrical.Console"/>, <see cref="Laptop"/>, and <see cref="Tablet"/> screens.
/// </summary>
internal sealed class ScreenLodManager : MonoBehaviour {
	/// <summary>
	/// Two-phase deferred capture state so screens wake for one <c>Update()</c> and standard Canvas pass
	/// before <see cref="Camera.onPostRender"/> snapshots them without <c>Canvas.ForceUpdateCanvases()</c>.
	/// </summary>
	private enum WarmUpStage : byte {
		None = 0,
		AwaitingPostRender = 1,
		Completed = 2
	}

	/// <summary>
	/// Runtime tracking state for a single registered Computer, Console, Laptop, or Tablet screen.
	/// </summary>
	private sealed class TrackedScreen {
		public Thing Owner;
		public Computer Computer;
		public Laptop Laptop;
		public Tablet Tablet;
		public GameObject ScreenObject;
		public RectTransform ScreenRect;
		public GraphicRaycaster Raycaster;
		public int ListIndex = -1;

		public ScreenLodBand CurrentLod = ScreenLodBand.Culled;
		public ScreenLodBand DesiredBand = ScreenLodBand.Culled;
		public bool DirtyImmediate = true;
		public bool CanRender;
		public bool IsVisibleFront;
		public bool PinnedLive;
		public bool InFadeRamp;

		public float PhysicalSizeScale = 1f;
		public float LiveSizeScale = 1f;
		public float LastDistSq = float.MaxValue;
		public float LiveScore;
		public float NextScaleCheckTime;
		public float NextRefreshTime;

		public int DesiredProxyResolution;
		public int PendingCaptureResolution;
		public WarmUpStage WarmUp;
		public int WarmUpReadyFrame;
		public bool HasFingerprint;
		public uint LastFingerprint;
		public byte BackoffStep;

		public readonly ScreenProxy Proxy = new();
	}

	private sealed class LiveScoreComparer : IComparer<TrackedScreen> {
		public static readonly LiveScoreComparer Instance = new();
		public int Compare(TrackedScreen a, TrackedScreen b) => a!.LiveScore.CompareTo(b!.LiveScore);
	}

	private sealed class DistSqComparer : IComparer<TrackedScreen> {
		public static readonly DistSqComparer Instance = new();
		public int Compare(TrackedScreen a, TrackedScreen b) => a!.LastDistSq.CompareTo(b!.LastDistSq);
	}

	private sealed class RefreshTimeComparer : IComparer<TrackedScreen> {
		public static readonly RefreshTimeComparer Instance = new();
		public int Compare(TrackedScreen a, TrackedScreen b) => a!.NextRefreshTime.CompareTo(b!.NextRefreshTime);
	}

	// Matches vanilla Computer.GRAPHICS_RAYCAST_SQR_RANGE (4 m).
	private const float InteractRaycastDistSq = 16f;
	// 1.5 m proximity grace so spinning around right at a console feels instantaneous.
	private const float NearTurnGraceDistSq = 2.25f;
	// Base radius within which screens stay in the per-frame Hot tier.
	private const float BaseHotZoneRadius = 26f;

	private const float SizeScaleRecheckSeconds = 3.0f;

	private static ScreenLodManager _instance;
	private static readonly Dictionary<Thing, TrackedScreen> _tracked = new();
	private static readonly List<TrackedScreen> _trackedList = new();
	private static readonly List<TrackedScreen> _liveCandidates = new(64);
	private static readonly List<TrackedScreen> _proxyVisibleEntries = new(128);
	private static readonly List<TrackedScreen> _firstCaptureCandidates = new(32);
	private static readonly List<TrackedScreen> _periodicCaptureCandidates = new(64);
	private static readonly List<TrackedScreen> _activeWarmUps = new(8);

	private static Thing _aimedThing;
	private static TrackedScreen _aimedEntry;
	private static Camera _frameMainCamera;
	private static bool _isCapturingInPostRender;

	private int _coldPhase;
	private Vector3 _lastCamPos;

	/// <summary>
	/// Registers a <see cref="Computer"/> or <see cref="Assets.Scripts.Objects.Electrical.Console"/> screen for LOD management.
	/// </summary>
	public static void Register(Computer computer) {
		if (computer == null) return;
		RegisterInternal(computer, computer, laptop: null, tablet: null, computer.Screen, computer._GraphicRaycaster);
	}

	/// <summary>
	/// Registers a <see cref="Laptop"/> screen for LOD management.
	/// </summary>
	public static void Register(Laptop laptop) {
		if (laptop == null) return;
		RegisterInternal(laptop, computer: null, laptop, tablet: null, laptop.Screen, laptop._graphicRaycaster);
	}

	/// <summary>
	/// Registers a <see cref="Tablet"/> screen for LOD management.
	/// </summary>
	public static void Register(Tablet tablet) {
		if (tablet == null) return;
		GraphicRaycaster raycaster = tablet.Screen != null ? tablet.Screen.GetComponent<GraphicRaycaster>() : null;
		RegisterInternal(tablet, computer: null, laptop: null, tablet, tablet.Screen, raycaster);
	}

	/// <summary>
	/// Shared registration path for Computer, Laptop, and Tablet screens.
	/// </summary>
	private static void RegisterInternal(
		Thing owner,
		Computer computer,
		Laptop laptop,
		Tablet tablet,
		GameObject screenObject,
		GraphicRaycaster raycaster
	) {
		if (GameManager.IsBatchMode || !owner.IsAlive() || owner.IsCursor || screenObject == null || _tracked.ContainsKey(owner)) {
			return;
		}

		RectTransform screenRect = screenObject.GetComponent<RectTransform>();
		if (screenRect == null) {
			return;
		}

		EnsureRunner();
		float physScale = computer != null ? ComputeSizeScale(screenRect) : 1f;
		TrackedScreen entry = new() {
			Owner = owner,
			Computer = computer,
			Laptop = laptop,
			Tablet = tablet,
			ScreenObject = screenObject,
			ScreenRect = screenRect,
			Raycaster = raycaster,
			ListIndex = _trackedList.Count,
			PhysicalSizeScale = physScale,
			LiveSizeScale = ScreenLodMath.ComputeLiveSizeScale(physScale),
			NextScaleCheckTime = computer != null ? Time.unscaledTime + SizeScaleRecheckSeconds : float.MaxValue,
			DirtyImmediate = true
		};

		_tracked[owner] = entry;
		_trackedList.Add(entry);

		if (ReferenceEquals(owner, _aimedThing)) {
			_aimedEntry = entry;
		}

		if (ScreenLodConfig.Current.Enabled) {
			if (raycaster != null && entry != _aimedEntry) {
				raycaster.enabled = false;
			}
		} else if (computer != null) {
			computer._humanInZone = true;
			computer.EnableAppropriateScreen();
		}
	}

	/// <summary>
	/// Unregisters a screen owner in O(1) via swap-remove and destroys its snapshot proxy.
	/// </summary>
	public static void Unregister(Thing owner) {
		if (ReferenceEquals(owner, null)) return;
		if (_tracked.TryGetValue(owner, out TrackedScreen entry)) {
			RemoveTrackedAt(entry.ListIndex);
		}
	}

	/// <summary>
	/// Marks a tracked screen dirty so its LOD, raycaster, and proxy snapshot refresh immediately.
	/// Re-binds the screen transform if a modded or multi-state device swapped its screen object.
	/// </summary>
	public static void NotifyStateChanged(Thing owner) {
		if (GameManager.IsBatchMode || owner == null) return;
		if (!_tracked.TryGetValue(owner, out TrackedScreen entry)) return;

		GameObject currentScreen = ResolveScreenObject(entry);
		if (currentScreen != null && currentScreen != entry.ScreenObject) {
			RectTransform newRect = currentScreen.GetComponent<RectTransform>();
			if (newRect != null) {
				CancelWarmUp(entry);
				ScreenProxyRenderer.Destroy(entry.Proxy);
				entry.ScreenObject = currentScreen;
				entry.ScreenRect = newRect;
				entry.Raycaster = ResolveRaycaster(entry);
				entry.DesiredProxyResolution = 0;
				if (entry.Computer != null) {
					entry.PhysicalSizeScale = ComputeSizeScale(newRect);
					entry.LiveSizeScale = ScreenLodMath.ComputeLiveSizeScale(entry.PhysicalSizeScale);
				}
			}
		}

		entry.DirtyImmediate = true;
		entry.HasFingerprint = false;
		entry.BackoffStep = 0;
		entry.NextRefreshTime = 0f;
		entry.Proxy.TransformSynced = false;

		if (!ScreenLodConfig.Current.Enabled) {
			return;
		}

		// Prevent distant Laptops/Tablets whose vanilla methods just called Screen.SetActive(true) from flashing live.
		if (!CanRenderScreen(entry)) {
			SetCulled(entry);
		} else if (entry.CurrentLod >= ScreenLodBand.ProxyHi && entry.WarmUp == WarmUpStage.None && entry.Proxy.HasValidTexture) {
			SetLiveScreenActive(entry, false);
		}
	}

	/// <summary>
	/// Synchronously updates aim-gated <see cref="GraphicRaycaster"/> state right after
	/// <see cref="CursorManager.SetCursorTarget"/> so <c>EventSystem.RaycastAll</c> only tests the single aimed screen.
	/// </summary>
	public static void OnCursorTargetUpdated(Thing foundThing) {
		if (GameManager.IsBatchMode || !ScreenLodConfig.Current.Enabled) {
			return;
		}

		if (!ReferenceEquals(foundThing, _aimedThing)) {
			TrackedScreen prev = _aimedEntry;
			_aimedThing = foundThing;
			_aimedEntry = foundThing != null && _tracked.TryGetValue(foundThing, out TrackedScreen next) ? next : null;

			if (prev != null) {
				prev.DirtyImmediate = true;
				UpdateRaycasterState(prev);
			}
		}

		if (_aimedEntry != null && _aimedEntry.Owner.IsAlive()) {
			_aimedEntry.DirtyImmediate = true;
			if (CanRenderScreen(_aimedEntry)) {
				_aimedEntry.CanRender = true;
				if (_aimedEntry.LastDistSq > InteractRaycastDistSq && Camera.main != null && _aimedEntry.ScreenRect != null) {
					_aimedEntry.LastDistSq = (_aimedEntry.ScreenRect.position - Camera.main.transform.position).sqrMagnitude;
				}
				CancelWarmUp(_aimedEntry);
				ApplyLiveLod(_aimedEntry, ScreenLodBand.InteractiveLive);
			}
			UpdateRaycasterState(_aimedEntry);
		}
	}

	/// <summary>
	/// Re-applies aim-gated <see cref="GraphicRaycaster"/> state after vanilla <see cref="Laptop.Update100MS"/> runs.
	/// </summary>
	public static void SyncRaycaster(Thing owner) {
		if (GameManager.IsBatchMode || owner == null || !ScreenLodConfig.Current.Enabled) {
			return;
		}
		if (_tracked.TryGetValue(owner, out TrackedScreen entry)) {
			UpdateRaycasterState(entry);
		}
	}

	/// <summary>
	/// Applies updated configuration or vanilla graphics preset changes across all tracked screens.
	/// </summary>
	public static void OnSettingsChanged(EffectiveLodSettings previous, EffectiveLodSettings current) {
		if (GameManager.IsBatchMode) return;

		if (!current.Enabled) {
			DisableAndRestoreVanilla();
			return;
		}

		bool resChanged = !Mathf.Approximately(previous.ResolutionScale, current.ResolutionScale)
			|| previous.MaxLargeProxyResolution != current.MaxLargeProxyResolution;

		for (int i = 0; i < _trackedList.Count; i++) {
			TrackedScreen entry = _trackedList[i];
			entry.DirtyImmediate = true;
			if (resChanged) {
				entry.NextRefreshTime = 0f;
			}
			UpdateRaycasterState(entry);
		}
	}

	/// <summary>
	/// Destroys all tracked proxies, shared capture resources, and the runner object.
	/// </summary>
	public static void ClearSessionState() {
		CleanupAllTracked();
		if (_instance != null) {
			ScreenLodManager runner = _instance;
			_instance = null;
			Object.Destroy(runner.gameObject);
		}
	}

	private static void CleanupAllTracked() {
		_activeWarmUps.Clear();
		_liveCandidates.Clear();
		_proxyVisibleEntries.Clear();
		_firstCaptureCandidates.Clear();
		_periodicCaptureCandidates.Clear();
		_aimedThing = null;
		_aimedEntry = null;
		_frameMainCamera = null;

		for (int i = 0; i < _trackedList.Count; i++) {
			ScreenProxyRenderer.Destroy(_trackedList[i].Proxy);
		}
		_tracked.Clear();
		_trackedList.Clear();
		ScreenProxyRenderer.ResetSharedResources();
	}

	private static void DisableAndRestoreVanilla() {
		_activeWarmUps.Clear();
		_liveCandidates.Clear();
		_proxyVisibleEntries.Clear();
		_firstCaptureCandidates.Clear();
		_periodicCaptureCandidates.Clear();

		for (int i = 0; i < _trackedList.Count; i++) {
			TrackedScreen entry = _trackedList[i];
			entry.WarmUp = WarmUpStage.None;
			entry.CurrentLod = ScreenLodBand.Culled;
			entry.DesiredBand = ScreenLodBand.Culled;
			entry.DesiredProxyResolution = 0;
			entry.HasFingerprint = false;
			entry.BackoffStep = 0;
			ScreenProxyRenderer.Destroy(entry.Proxy);

			if (!entry.Owner.IsAlive()) continue;

			if (entry.Computer != null) {
				entry.Computer._humanInZone = true;
				entry.Computer.EnableAppropriateScreen();
			} else if (entry.Laptop != null && entry.ScreenObject != null) {
				entry.ScreenObject.SetActive(entry.Laptop.ShowComputerScreen);
			} else if (entry.Tablet != null) {
				entry.Tablet.CheckScreen();
			}

			if (entry.Raycaster != null) {
				entry.Raycaster.enabled = true;
			}
		}
	}

	private static void RemoveTrackedAt(int index) {
		if (index < 0 || index >= _trackedList.Count) return;

		TrackedScreen entry = _trackedList[index];
		CancelWarmUp(entry);
		ScreenProxyRenderer.Destroy(entry.Proxy);

		if (!ReferenceEquals(entry.Owner, null)) {
			_tracked.Remove(entry.Owner);
		}
		if (ReferenceEquals(_aimedEntry, entry)) {
			_aimedEntry = null;
		}
		if (ReferenceEquals(_aimedThing, entry.Owner)) {
			_aimedThing = null;
		}

		int lastIndex = _trackedList.Count - 1;
		if (index != lastIndex) {
			TrackedScreen tail = _trackedList[lastIndex];
			_trackedList[index] = tail;
			tail.ListIndex = index;
		}
		_trackedList.RemoveAt(lastIndex);
		entry.ListIndex = -1;
	}

	private static void EnsureRunner() {
		if (_instance != null) return;
		GameObject go = new("ScreenLod_Manager");
		DontDestroyOnLoad(go);
		_instance = go.AddComponent<ScreenLodManager>();
	}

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
			float interval = ScreenLodMath.ComputeBackoffRefreshInterval(
				baseInterval,
				settings.AdaptiveRefreshBackoff,
				entry.CurrentLod,
				entry.BackoffStep
			);

			entry.NextRefreshTime = entry.Proxy.HasValidTexture
				? now + interval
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

		if (entry.Computer != null && now >= entry.NextScaleCheckTime) {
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
			|| HasActiveUiSelection(entry);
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
				// Peripheral live candidate exceeds budget -> demote smoothly to ProxyHi.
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
				entry.Computer != null,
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

	private static void StartWarmUp(TrackedScreen entry) {
		if (entry.WarmUp != WarmUpStage.None) return;

		bool alreadyLiveAndReady = entry.ScreenObject != null
			&& entry.ScreenObject.activeInHierarchy
			&& (entry.Computer == null || entry.Computer._humanInZone);

		SetLiveScreenActive(entry, true);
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

	private static void CancelWarmUp(TrackedScreen entry) {
		if (entry.WarmUp == WarmUpStage.None) return;
		entry.WarmUp = WarmUpStage.None;
		_activeWarmUps.Remove(entry);
	}

	private static LodProfile GetProfile(TrackedScreen entry) {
		if (entry.Computer != null) return ScreenLodMath.ComputerProfile;
		if (entry.Laptop != null) return ScreenLodMath.LaptopProfile;
		return ScreenLodMath.TabletProfile;
	}

	private static bool CanRenderScreen(TrackedScreen entry) {
		if (entry.Computer != null) {
			Computer comp = entry.Computer;
			if (comp.IsOccluded || !comp.OnOff || !comp.Powered) {
				return false;
			}
			if (comp is Assets.Scripts.Objects.Electrical.Console console && console.CurrentBuildStateIndex == 0) {
				return false;
			}
			return true;
		}

		if (entry.Laptop != null) {
			Laptop laptop = entry.Laptop;
			return !laptop.IsOccluded && !laptop.IsHiddenInSlot && laptop.OnOff && laptop.Powered;
		}

		Tablet tablet = entry.Tablet;
		return tablet != null && !tablet.IsOccluded && !tablet.IsHiddenInSlot && tablet.OnOff && tablet.Powered;
	}

	private static bool IsHeldInLocalHand(TrackedScreen entry) {
		DynamicThing held = (DynamicThing)entry.Tablet ?? entry.Laptop;
		return held != null
			&& held.ParentSlot != null
			&& held.ParentSlot.IsHandSlot
			&& ReferenceEquals(held.RootParentHuman, InventoryManager.ParentHuman);
	}

	private static bool HasActiveUiSelection(TrackedScreen entry) {
		if (entry.ScreenObject == null || !entry.ScreenObject.activeInHierarchy) {
			return false;
		}
		EventSystem es = EventSystem.current;
		if (es == null) {
			return false;
		}
		GameObject selected = es.currentSelectedGameObject;
		return selected != null
			&& selected.activeInHierarchy
			&& selected.transform.IsChildOf(entry.ScreenObject.transform);
	}

	private static void ApplyLiveLod(TrackedScreen entry, ScreenLodBand lod) {
		entry.CurrentLod = lod;
		SetLiveScreenActive(entry, true);
		ScreenProxyRenderer.HideAndRelease(entry.Proxy);
		entry.DesiredProxyResolution = 0;
		entry.HasFingerprint = false;
		entry.BackoffStep = 0;
		UpdateRaycasterState(entry);
	}

	private static void SetCulled(TrackedScreen entry) {
		CancelWarmUp(entry);
		entry.CurrentLod = ScreenLodBand.Culled;
		SetLiveScreenActive(entry, false);
		ScreenProxyRenderer.HideAndRelease(entry.Proxy);
		entry.DesiredProxyResolution = 0;
		entry.HasFingerprint = false;
		entry.BackoffStep = 0;
		UpdateRaycasterState(entry);
	}

	private static void UpdateRaycasterState(TrackedScreen entry) {
		if (entry.Raycaster == null) return;
		bool enable = entry.CanRender
			&& entry.CurrentLod == ScreenLodBand.InteractiveLive
			&& ((ReferenceEquals(entry, _aimedEntry) && entry.LastDistSq <= InteractRaycastDistSq)
				|| IsHeldInLocalHand(entry)
				|| HasActiveUiSelection(entry));
		if (entry.Raycaster.enabled != enable) {
			entry.Raycaster.enabled = enable;
		}
	}

	private static void SetLiveScreenActive(TrackedScreen entry, bool active) {
		if (entry.Computer != null) {
			if (entry.Computer._humanInZone != active) {
				entry.Computer._humanInZone = active;
				entry.Computer.EnableAppropriateScreen();
			} else if (entry.ScreenObject != null && entry.ScreenObject.activeSelf != active) {
				entry.ScreenObject.SetActive(active);
			}
		} else if (entry.ScreenObject != null && entry.ScreenObject.activeSelf != active) {
			entry.ScreenObject.SetActive(active);
		}
	}

	private static GameObject ResolveScreenObject(TrackedScreen entry) {
		if (entry.Computer != null) return entry.Computer.Screen;
		if (entry.Laptop != null) return entry.Laptop.Screen;
		return entry.Tablet?.Screen;
	}

	private static GraphicRaycaster ResolveRaycaster(TrackedScreen entry) {
		if (entry.Computer != null) return entry.Computer._GraphicRaycaster;
		if (entry.Laptop != null) return entry.Laptop._graphicRaycaster;
		return entry.ScreenObject != null ? entry.ScreenObject.GetComponent<GraphicRaycaster>() : null;
	}

	private static float ComputeSizeScale(RectTransform rectTf) {
		if (rectTf == null) return 1f;
		Rect r = rectTf.rect;
		Vector3 lossy = rectTf.lossyScale;
		return ScreenLodMath.ComputeSizeScale(r.width * lossy.x, r.height * lossy.y);
	}
}
