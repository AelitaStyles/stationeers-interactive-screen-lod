// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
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
/// Manages LOD visibility, the live-canvas budget, aim-gated raycasting, and two-phase snapshot proxy
/// captures for in-world <see cref="Computer"/>, <see cref="Assets.Scripts.Objects.Electrical.Console"/>,
/// <see cref="Laptop"/>, and <see cref="Tablet"/> screens.
/// </summary>
internal sealed partial class ScreenLodManager : MonoBehaviour {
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
		public bool IsCustom;
		public int CustomProfileKind;
		public bool EventDriven;
		public Func<bool> CustomCanRender;
		public Func<bool> CustomIsPinnedLive;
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
	/// Registers a custom mod WorldSpace screen for LOD management.
	/// </summary>
	public static bool RegisterCustom(
		Thing owner,
		GameObject screenObject,
		GraphicRaycaster raycaster,
		int profileKind,
		bool eventDriven,
		Func<bool> canRender,
		Func<bool> isPinnedLive
	) {
		if (GameManager.IsBatchMode || !owner.IsAlive() || owner.IsCursor || screenObject == null) {
			return false;
		}

		if (_tracked.TryGetValue(owner, out TrackedScreen existing)) {
			if (!existing.IsCustom) {
				return false;
			}
			RectTransform newRect = screenObject.GetComponent<RectTransform>();
			if (newRect == null) {
				return false;
			}
			if (existing.ScreenObject != screenObject) {
				CancelWarmUp(existing);
				ScreenProxyRenderer.Destroy(existing.Proxy);
				existing.ScreenObject = screenObject;
				existing.ScreenRect = newRect;
				existing.DesiredProxyResolution = 0;
			}
			existing.Raycaster = raycaster;
			existing.CustomProfileKind = profileKind;
			existing.EventDriven = eventDriven;
			existing.CustomCanRender = canRender;
			existing.CustomIsPinnedLive = isPinnedLive;
			existing.PhysicalSizeScale = profileKind == (int)ScreenLodCustomProfile.Console ? ComputeSizeScale(newRect) : 1f;
			existing.LiveSizeScale = ScreenLodMath.ComputeLiveSizeScale(existing.PhysicalSizeScale);
			NotifyStateChanged(owner);
			return true;
		}

		return RegisterInternal(
			owner,
			computer: null,
			laptop: null,
			tablet: null,
			screenObject,
			raycaster,
			isCustom: true,
			customProfileKind: profileKind,
			eventDriven: eventDriven,
			customCanRender: canRender,
			customIsPinnedLive: isPinnedLive
		);
	}

	/// <summary>
	/// Shared registration path for Computer, Laptop, Tablet, and custom mod screens.
	/// </summary>
	private static bool RegisterInternal(
		Thing owner,
		Computer computer,
		Laptop laptop,
		Tablet tablet,
		GameObject screenObject,
		GraphicRaycaster raycaster,
		bool isCustom = false,
		int customProfileKind = 0,
		bool eventDriven = false,
		Func<bool> customCanRender = null,
		Func<bool> customIsPinnedLive = null
	) {
		if (GameManager.IsBatchMode || !owner.IsAlive() || owner.IsCursor || screenObject == null || _tracked.ContainsKey(owner)) {
			return false;
		}

		RectTransform screenRect = screenObject.GetComponent<RectTransform>();
		if (screenRect == null) {
			return false;
		}

		EnsureRunner();
		bool useSizeScale = computer != null || (isCustom && customProfileKind == (int)ScreenLodCustomProfile.Console);
		float physScale = useSizeScale ? ComputeSizeScale(screenRect) : 1f;
		TrackedScreen entry = new() {
			Owner = owner,
			Computer = computer,
			Laptop = laptop,
			Tablet = tablet,
			IsCustom = isCustom,
			CustomProfileKind = customProfileKind,
			EventDriven = eventDriven,
			CustomCanRender = customCanRender,
			CustomIsPinnedLive = customIsPinnedLive,
			ScreenObject = screenObject,
			ScreenRect = screenRect,
			Raycaster = raycaster,
			ListIndex = _trackedList.Count,
			PhysicalSizeScale = physScale,
			LiveSizeScale = ScreenLodMath.ComputeLiveSizeScale(physScale),
			NextScaleCheckTime = useSizeScale ? Time.unscaledTime + SizeScaleRecheckSeconds : float.MaxValue,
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
		} else if (isCustom) {
			screenObject.SetActive(CanRenderScreen(entry));
		}

		return true;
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
			} else if (entry.IsCustom && entry.ScreenObject != null) {
				entry.ScreenObject.SetActive(CanRenderScreen(entry));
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
}
