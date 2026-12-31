// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Assets.Scripts;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Electrical;
using Assets.Scripts.Objects.Items;
using Stationeers.ModKit;
using UnityEngine;
using UnityEngine.UI;

namespace ScreenLod;

/// <summary>
/// Tracks registered in-world <see cref="Computer"/>, <see cref="Assets.Scripts.Objects.Electrical.Console"/>,
/// <see cref="Laptop"/>, <see cref="Tablet"/>, and custom mod screens and dispatches state, aim, and settings updates.
/// </summary>
internal static class ScreenLodManager {
	/// <summary>Matches vanilla <c>Computer.GRAPHICS_RAYCAST_SQR_RANGE</c> (4 m).</summary>
	internal const float InteractRaycastDistSq = 16f;

	private static readonly SingletonHost<ScreenLodRunner> RunnerHost = new("ScreenLod_Manager");
	private static readonly Dictionary<Thing, TrackedScreen> _tracked = new();
	private static readonly Dictionary<Thing, RectTransform> _captureRectOverrides = new();
	private static readonly List<TrackedScreen> _trackedList = new();

	private static Thing _aimedThing;
	private static TrackedScreen _aimedEntry;

	/// <summary>Dense list of currently tracked screens for frame evaluation.</summary>
	internal static List<TrackedScreen> TrackedList => _trackedList;

	/// <summary>Currently aimed tracked screen, or <c>null</c>.</summary>
	internal static TrackedScreen AimedEntry => _aimedEntry;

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
		if (!CanAcceptRegistration(owner, screenObject)) {
			return false;
		}

		if (_tracked.TryGetValue(owner, out TrackedScreen existing)) {
			return UpdateExistingCustomScreen(existing, screenObject, raycaster, profileKind, eventDriven, canRender, isPinnedLive);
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
	/// Unregisters a screen owner in O(1) via swap-remove and destroys its snapshot proxy.
	/// </summary>
	public static void Unregister(Thing owner) {
		if (ReferenceEquals(owner, null)) return;
		if (!owner.IsAlive()) {
			_captureRectOverrides.Remove(owner);
		}
		if (_tracked.TryGetValue(owner, out TrackedScreen entry)) {
			RemoveTrackedAt(entry.ListIndex);
		}
	}

	/// <summary>
	/// Sets or clears a capture-rect override for <paramref name="owner"/> so distant snapshot proxies
	/// match an aperture-fitted overlay rect rather than the host's unscaled vanilla Canvas rect.
	/// </summary>
	public static void SetCaptureRect(Thing owner, RectTransform captureRect) {
		if (GameManager.IsBatchMode || ReferenceEquals(owner, null)) {
			return;
		}

		if (captureRect == null) {
			_captureRectOverrides.Remove(owner);
		} else {
			if (!owner.IsAlive()) return;
			_captureRectOverrides[owner] = captureRect;
		}

		if (!_tracked.TryGetValue(owner, out TrackedScreen entry) || entry.CaptureRect == captureRect) {
			return;
		}

		entry.CaptureRect = captureRect;
		entry.RefreshSizeScale(Time.unscaledTime);
		MarkEntryDirty(entry);
	}

	/// <summary>
	/// Marks a tracked screen dirty so its LOD, raycaster, and proxy snapshot refresh immediately.
	/// Re-binds the screen transform if a modded or multi-state device swapped its screen object.
	/// </summary>
	public static void NotifyStateChanged(Thing owner) {
		if (GameManager.IsBatchMode || !owner.IsAlive()) return;
		if (!_tracked.TryGetValue(owner, out TrackedScreen entry)) return;

		TryRebindSwappedScreen(entry);
		MarkEntryDirty(entry);

		if (ScreenLodConfig.Current.Enabled) {
			ApplyImmediateDirtyState(entry);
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
			SwitchAimedTarget(foundThing);
		}

		PromoteAimedEntry();
	}

	/// <summary>
	/// Re-applies aim-gated <see cref="GraphicRaycaster"/> state after vanilla <see cref="Laptop.Update100MS"/> runs.
	/// </summary>
	public static void SyncRaycaster(Thing owner) {
		if (GameManager.IsBatchMode || !owner.IsAlive() || !ScreenLodConfig.Current.Enabled) {
			return;
		}
		if (_tracked.TryGetValue(owner, out TrackedScreen entry)) {
			entry.UpdateRaycasterState(_aimedEntry, InteractRaycastDistSq);
		}
	}

	/// <summary>
	/// Applies updated configuration or vanilla graphics preset changes across all tracked screens.
	/// </summary>
	public static void OnSettingsChanged(EffectiveLodSettings previous, EffectiveLodSettings current) {
		if (GameManager.IsBatchMode) return;

		if (!current.Enabled) {
			if (previous.Enabled) {
				DisableAndRestoreVanilla();
			}
			return;
		}

		bool resChanged = !ScreenLodMath.Approximately(previous.ResolutionScale, current.ResolutionScale)
			|| previous.MaxLargeProxyResolution != current.MaxLargeProxyResolution;
		bool reenabled = !previous.Enabled;

		for (int i = 0; i < _trackedList.Count; i++) {
			TrackedScreen entry = _trackedList[i];
			entry.DirtyImmediate = true;
			if (resChanged || reenabled) {
				entry.NextRefreshTime = 0f;
			}
			entry.UpdateRaycasterState(_aimedEntry, InteractRaycastDistSq);
		}
	}

	/// <summary>
	/// Destroys all tracked proxies, shared capture resources, and the runner object.
	/// </summary>
	public static void ClearSessionState() {
		ScreenLodCapturePipeline.UnsubscribePostRender();
		CleanupAllTracked();
		RunnerHost.Destroy();
	}

	/// <summary>
	/// Unsubscribes camera callbacks and releases tracked proxies when the active runner is destroyed externally.
	/// </summary>
	internal static void OnRunnerDestroyed(ScreenLodRunner runner) {
		ScreenLodCapturePipeline.UnsubscribePostRender();
		if (ReferenceEquals(RunnerHost.Instance, runner)) {
			RunnerHost.NotifyDestroyed(runner);
			CleanupAllTracked();
		}
	}

	/// <summary>
	/// Returns <c>true</c> when <paramref name="owner"/> and <paramref name="screenObject"/> are eligible for LOD tracking.
	/// </summary>
	private static bool CanAcceptRegistration(Thing owner, GameObject screenObject) {
		return !GameManager.IsBatchMode && owner.IsAlive() && !owner.IsCursor && screenObject != null;
	}

	/// <summary>
	/// Updates an already-registered custom screen in place, rebinding its screen GameObject if replaced.
	/// </summary>
	private static bool UpdateExistingCustomScreen(
		TrackedScreen existing,
		GameObject screenObject,
		GraphicRaycaster raycaster,
		int profileKind,
		bool eventDriven,
		Func<bool> canRender,
		Func<bool> isPinnedLive
	) {
		if (!existing.IsCustom) {
			return false;
		}
		RectTransform newRect = screenObject.GetComponent<RectTransform>();
		if (newRect == null) {
			return false;
		}

		if (existing.ScreenObject != screenObject) {
			RebindScreenTransform(existing, screenObject, newRect);
		}

		existing.Raycaster = raycaster;
		existing.CustomProfileKind = profileKind;
		existing.EventDriven = eventDriven;
		existing.CustomCanRender = canRender;
		existing.CustomIsPinnedLive = isPinnedLive;
		existing.RefreshSizeScale(Time.unscaledTime);
		NotifyStateChanged(existing.Owner);
		return true;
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
		if (!CanAcceptRegistration(owner, screenObject) || _tracked.ContainsKey(owner)) {
			return false;
		}

		RectTransform screenRect = screenObject.GetComponent<RectTransform>();
		if (screenRect == null) {
			return false;
		}

		RunnerHost.GetOrCreate();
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
			CaptureRect = _captureRectOverrides.TryGetValue(owner, out RectTransform overrideRect) ? overrideRect : null,
			Raycaster = raycaster,
			ListIndex = _trackedList.Count,
			DirtyImmediate = true
		};
		entry.RefreshSizeScale(Time.unscaledTime);

		_tracked[owner] = entry;
		_trackedList.Add(entry);

		if (ReferenceEquals(owner, _aimedThing)) {
			_aimedEntry = entry;
		}

		ApplyInitialRegistrationState(entry);
		return true;
	}

	/// <summary>
	/// Applies initial raycaster gating or vanilla fallback visibility immediately after registration.
	/// </summary>
	private static void ApplyInitialRegistrationState(TrackedScreen entry) {
		if (ScreenLodConfig.Current.Enabled) {
			if (entry.Raycaster != null && entry != _aimedEntry) {
				entry.Raycaster.enabled = false;
			}
			return;
		}

		if (entry.Computer != null) {
			entry.Computer._humanInZone = true;
			if (entry.Computer.Screen != null) {
				entry.Computer.EnableAppropriateScreen();
			}
		} else if (entry.IsCustom) {
			entry.ScreenObject.SetActive(entry.CanRenderScreen());
		}
	}

	/// <summary>
	/// Rebinds <paramref name="entry"/> when its owning device swaps to a different screen <see cref="GameObject"/>.
	/// </summary>
	private static void TryRebindSwappedScreen(TrackedScreen entry) {
		GameObject currentScreen = entry.ResolveScreenObject();
		if (currentScreen == null || currentScreen == entry.ScreenObject) {
			return;
		}

		RectTransform newRect = currentScreen.GetComponent<RectTransform>();
		if (newRect == null) {
			return;
		}

		RebindScreenTransform(entry, currentScreen, newRect);
		entry.Raycaster = entry.ResolveRaycaster();
		if (entry.Computer != null) {
			entry.RefreshSizeScale(Time.unscaledTime);
		}
	}

	/// <summary>
	/// Cancels warm-up, destroys any stale proxy, and binds a new screen root and <see cref="RectTransform"/>.
	/// </summary>
	private static void RebindScreenTransform(TrackedScreen entry, GameObject newScreen, RectTransform newRect) {
		ScreenLodCapturePipeline.CancelWarmUp(entry);
		ScreenProxyRenderer.Destroy(entry.Proxy);
		entry.ScreenObject = newScreen;
		entry.ScreenRect = newRect;
		entry.DesiredProxyResolution = 0;
	}

	/// <summary>
	/// Resets dirty, fingerprint, backoff, and transform sync flags so the next frame refreshes <paramref name="entry"/>.
	/// </summary>
	private static void MarkEntryDirty(TrackedScreen entry) {
		entry.DirtyImmediate = true;
		entry.HasFingerprint = false;
		entry.BackoffStep = 0;
		entry.NextRefreshTime = 0f;
		entry.Proxy.TransformSynced = false;
	}

	/// <summary>
	/// Immediately culls or suppresses live-canvas flashing for distant screens that just mutated state.
	/// </summary>
	private static void ApplyImmediateDirtyState(TrackedScreen entry) {
		if (!entry.CanRenderScreen()) {
			ScreenLodEvaluator.SetCulled(entry, _aimedEntry);
		} else if ((entry.CurrentLod == ScreenLodBand.Culled && !entry.IsHeldInLocalHand())
			|| (entry.CurrentLod >= ScreenLodBand.ProxyHi && !entry.IsWarmingUp && (entry.Proxy.IsReady || !entry.IsVisibleFront))) {
			entry.SetLiveScreenActive(false);
		}
	}

	/// <summary>
	/// Switches <see cref="_aimedThing"/> and <see cref="_aimedEntry"/>, updating the previously aimed screen's raycaster.
	/// </summary>
	private static void SwitchAimedTarget(Thing foundThing) {
		TrackedScreen prev = _aimedEntry;
		_aimedThing = foundThing;
		_aimedEntry = foundThing != null && _tracked.TryGetValue(foundThing, out TrackedScreen next) ? next : null;

		if (prev != null) {
			prev.DirtyImmediate = true;
			prev.UpdateRaycasterState(_aimedEntry, InteractRaycastDistSq);
		}
	}

	/// <summary>
	/// Promotes the currently aimed screen to <see cref="ScreenLodBand.InteractiveLive"/> when within
	/// interaction reach and refreshes its raycaster synchronously.
	/// </summary>
	private static void PromoteAimedEntry() {
		if (_aimedEntry == null || !_aimedEntry.IsValidForEvaluation) {
			return;
		}

		_aimedEntry.DirtyImmediate = true;
		if (Camera.main != null) {
			_aimedEntry.LastDistSq = (_aimedEntry.ScreenRect.position - Camera.main.transform.position).sqrMagnitude;
		}

		bool withinInteractReach = _aimedEntry.LastDistSq <= InteractRaycastDistSq * 1.25f || _aimedEntry.IsHeldInLocalHand();
		if (withinInteractReach && _aimedEntry.CanRenderScreen()) {
			_aimedEntry.CanRender = true;
			ScreenLodEvaluator.ApplyLiveLod(_aimedEntry, ScreenLodBand.InteractiveLive, _aimedEntry);
		} else {
			_aimedEntry.UpdateRaycasterState(_aimedEntry, InteractRaycastDistSq);
		}
	}

	/// <summary>
	/// Clears all tracking collections, destroys per-screen proxies, and releases shared capture resources.
	/// </summary>
	private static void CleanupAllTracked() {
		ScreenLodCapturePipeline.Clear(clearCamera: true);
		ScreenLodEvaluator.ClearBuffers();
		_aimedThing = null;
		_aimedEntry = null;

		for (int i = 0; i < _trackedList.Count; i++) {
			ScreenProxyRenderer.Destroy(_trackedList[i].Proxy);
		}
		_tracked.Clear();
		_captureRectOverrides.Clear();
		_trackedList.Clear();
		ScreenProxyRenderer.ResetSharedResources();
	}

	/// <summary>
	/// Releases all snapshot proxies and restores vanilla screen visibility and raycasters when LOD is disabled.
	/// </summary>
	private static void DisableAndRestoreVanilla() {
		ScreenLodCapturePipeline.Clear(clearCamera: false);
		ScreenLodEvaluator.ClearBuffers();

		for (int i = 0; i < _trackedList.Count; i++) {
			TrackedScreen entry = _trackedList[i];
			entry.ResetLodStateForDisable();
			ScreenProxyRenderer.Destroy(entry.Proxy);
			entry.RestoreVanillaVisibility();
		}
	}

	/// <summary>
	/// Removes the entry at <paramref name="index"/> in O(1) via swap-remove and destroys its proxy.
	/// </summary>
	internal static void RemoveTrackedAt(int index) {
		if (index < 0 || index >= _trackedList.Count) return;

		TrackedScreen entry = _trackedList[index];
		ScreenLodCapturePipeline.CancelWarmUp(entry);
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
}
