// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Assets.Scripts.Inventory;
using Assets.Scripts.Objects;
using Assets.Scripts.Objects.Electrical;
using Assets.Scripts.Objects.Items;
using Stationeers.ModKit;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ScreenLod;

/// <summary>
/// Two-phase deferred capture state so screens wake for one <c>Update()</c> and standard Canvas pass
/// before <see cref="Camera.onPostRender"/> snapshots them without <c>Canvas.ForceUpdateCanvases()</c>.
/// </summary>
internal enum WarmUpStage : byte {
	/// <summary>No capture pending.</summary>
	None = 0,
	/// <summary>Screen is awake and waiting for the post-render capture.</summary>
	AwaitingPostRender = 1,
	/// <summary>Capture finished and awaiting finalisation.</summary>
	Completed = 2
}

/// <summary>
/// Runtime tracking state and device-specific helpers for a single registered Computer, Console, Laptop,
/// Tablet, or custom mod screen.
/// </summary>
internal sealed class TrackedScreen {
	/// <summary>Seconds between size scale rechecks for console screens.</summary>
	public const float SizeScaleRecheckSeconds = 3.0f;

	/// <summary>Device that owns this screen.</summary>
	public Thing Owner;
	/// <summary>Owning computer or console, or null.</summary>
	public Computer Computer;
	/// <summary>Owning laptop, or null.</summary>
	public Laptop Laptop;
	/// <summary>Owning tablet, or null.</summary>
	public Tablet Tablet;
	/// <summary>True for screens registered by other mods through the public API.</summary>
	public bool IsCustom;
	/// <summary>Profile kind requested by a custom screen.</summary>
	public int CustomProfileKind;
	/// <summary>True when a custom screen only changes on notified events, so it can skip periodic refreshes.</summary>
	public bool EventDriven;
	/// <summary>Custom screen predicate deciding whether it may display.</summary>
	public Func<bool> CustomCanRender;
	/// <summary>Custom screen predicate that keeps it live regardless of distance.</summary>
	public Func<bool> CustomIsPinnedLive;
	/// <summary>Root object of the live canvas.</summary>
	public GameObject ScreenObject;
	/// <summary>Rect of the live canvas, used for distance, facing and proxy parenting.</summary>
	public RectTransform ScreenRect;
	/// <summary>Optional child rect used to frame and place snapshot proxies when an overlay fits a wider aperture.</summary>
	public RectTransform CaptureRect;
	/// <summary>Raycaster toggled so only the aimed screen takes pointer input.</summary>
	public GraphicRaycaster Raycaster;
	/// <summary>Position in the manager list, kept for swap-removal.</summary>
	public int ListIndex = -1;

	/// <summary>Band currently applied to the screen.</summary>
	public ScreenLodBand CurrentLod = ScreenLodBand.Culled;
	/// <summary>Band most recently requested by evaluation.</summary>
	public ScreenLodBand DesiredBand = ScreenLodBand.Culled;
	/// <summary>Forces re-evaluation on the next frame.</summary>
	public bool DirtyImmediate = true;
	/// <summary>Whether the device is currently allowed to display.</summary>
	public bool CanRender;
	/// <summary>Whether the screen faces the camera and is in front of it.</summary>
	public bool IsVisibleFront;
	/// <summary>Whether aim, UI focus or a custom predicate holds the screen live.</summary>
	public bool PinnedLive;
	/// <summary>Whether the proxy is in its distance fade-out ramp.</summary>
	public bool InFadeRamp;

	/// <summary>Distance multiplier from the physical screen size.</summary>
	public float PhysicalSizeScale = 1f;
	/// <summary>Softened size multiplier used for live budget scoring.</summary>
	public float LiveSizeScale = 1f;
	/// <summary>Squared camera distance at the last evaluation.</summary>
	public float LastDistSq = float.MaxValue;
	/// <summary>Live budget priority, lower is better.</summary>
	public float LiveScore;
	/// <summary>Time of the next size scale recheck.</summary>
	public float NextScaleCheckTime;
	/// <summary>Time the proxy snapshot is next due a refresh.</summary>
	public float NextRefreshTime;

	/// <summary>Resolution of the current proxy snapshot, or zero when none.</summary>
	public int DesiredProxyResolution;
	/// <summary>Resolution requested for the capture being scheduled.</summary>
	public int PendingCaptureResolution;
	/// <summary>Progress of the two-phase capture.</summary>
	public WarmUpStage WarmUp;
	/// <summary>First frame on which the warmed-up screen may be captured.</summary>
	public int WarmUpReadyFrame;
	/// <summary>Whether LastFingerprint is valid.</summary>
	public bool HasFingerprint;
	/// <summary>UI fingerprint taken at the last capture.</summary>
	public uint LastFingerprint;
	/// <summary>Adaptive refresh backoff level.</summary>
	public byte BackoffStep;

	/// <summary>Snapshot proxy for this screen.</summary>
	public readonly ScreenProxy Proxy = new();

	/// <summary>Returns <c>true</c> when this screen uses physical console dimensions to scale LOD distances.</summary>
	public bool UsesConsoleSizeScale =>
		Computer != null || (IsCustom && CustomProfileKind == (int)ScreenLodCustomProfile.Console);

	/// <summary>Returns <c>true</c> when the owning Thing, screen GameObject, and RectTransform are all alive.</summary>
	public bool IsValidForEvaluation => Owner.IsAlive() && ScreenRect != null && ScreenObject != null;

	/// <summary>Returns <c>true</c> when this screen is currently in a two-phase proxy capture warm-up.</summary>
	public bool IsWarmingUp => WarmUp != WarmUpStage.None;

	/// <summary>Resets LOD, warm-up, fingerprint, and backoff state when disabling LOD.</summary>
	public void ResetLodStateForDisable() {
		WarmUp = WarmUpStage.None;
		CurrentLod = ScreenLodBand.Culled;
		DesiredBand = ScreenLodBand.Culled;
		DesiredProxyResolution = 0;
		HasFingerprint = false;
		BackoffStep = 0;
	}

	/// <summary>Returns the <see cref="LodProfile"/> governing distances and proxy resolution for this screen.</summary>
	public LodProfile GetProfile() {
		if (IsCustom) return ScreenLodMath.GetCustomProfile(CustomProfileKind);
		if (Computer != null) return ScreenLodMath.ComputerProfile;
		if (Laptop != null) return ScreenLodMath.LaptopProfile;
		return ScreenLodMath.TabletProfile;
	}

	/// <summary>
	/// Returns <see cref="CaptureRect"/> when it is still an active-self descendant of <see cref="ScreenObject"/>,
	/// otherwise falls back to <see cref="ScreenRect"/>.
	/// </summary>
	public RectTransform ResolveCaptureRect() {
		if (CaptureRect != null
			&& ScreenObject != null
			&& CaptureRect.gameObject.activeSelf
			&& CaptureRect.IsChildOf(ScreenObject.transform)) {
			return CaptureRect;
		}
		return ScreenRect;
	}

	/// <summary>Recomputes physical and live size scales from the active capture rect and schedules the next recheck.</summary>
	public void RefreshSizeScale(float now) {
		if (!UsesConsoleSizeScale) {
			PhysicalSizeScale = 1f;
			LiveSizeScale = 1f;
			NextScaleCheckTime = float.MaxValue;
			return;
		}

		PhysicalSizeScale = ComputeSizeScale(ResolveCaptureRect());
		LiveSizeScale = ScreenLodMath.ComputeLiveSizeScale(PhysicalSizeScale);
		NextScaleCheckTime = now + SizeScaleRecheckSeconds;
	}

	/// <summary>Returns <c>true</c> while this screen is powered, unoccluded, and eligible to display.</summary>
	public bool CanRenderScreen() {
		if (IsCustom) return CanRenderCustom();
		if (Computer != null) return CanRenderComputer();
		if (Laptop != null) return CanRenderHandheld(Laptop);
		return CanRenderHandheld(Tablet);
	}

	/// <summary>Returns <c>true</c> when this screen is currently held in one of the local player's hands.</summary>
	public bool IsHeldInLocalHand() {
		DynamicThing held = ResolveDynamicOwner();
		return held != null
			&& held.ParentSlot != null
			&& held.ParentSlot.IsHandSlot
			&& InventoryManager.ParentHuman != null
			&& ReferenceEquals(held.RootParentHuman, InventoryManager.ParentHuman);
	}

	/// <summary>Returns <c>true</c> when Unity's <see cref="EventSystem"/> has an active selection inside this screen.</summary>
	public bool HasActiveUiSelection() {
		if (ScreenObject == null || !ScreenObject.activeInHierarchy) {
			return false;
		}
		EventSystem es = EventSystem.current;
		if (es == null) {
			return false;
		}
		GameObject selected = es.currentSelectedGameObject;
		return selected != null
			&& selected.activeInHierarchy
			&& selected.transform.IsChildOf(ScreenObject.transform);
	}

	/// <summary>Invokes the custom pinned-live predicate safely when present.</summary>
	public bool EvaluateCustomPinnedLive() {
		return IsCustom && InvokeCustomPredicate(CustomIsPinnedLive, defaultResult: false, "isPinnedLive");
	}

	/// <summary>Enables <see cref="Raycaster"/> only when the screen is interactive and aimed, held, or selected.</summary>
	public void UpdateRaycasterState(TrackedScreen aimedEntry, float interactDistSq) {
		if (Raycaster == null && Tablet != null && ScreenObject != null) {
			Raycaster = ScreenObject.GetComponent<GraphicRaycaster>();
		}
		if (Raycaster == null) return;

		bool enable = CanRender
			&& CurrentLod == ScreenLodBand.InteractiveLive
			&& ShouldEnableRaycaster(aimedEntry, interactDistSq);
		if (Raycaster.enabled != enable) {
			Raycaster.enabled = enable;
		}
	}

	/// <summary>Toggles the underlying live screen GameObject, keeping <see cref="Computer._humanInZone"/> in sync.</summary>
	public void SetLiveScreenActive(bool active) {
		if (Computer != null) {
			if (Computer._humanInZone != active) {
				Computer._humanInZone = active;
				if (Computer.Screen != null) {
					Computer.EnableAppropriateScreen();
				}
			} else if (ScreenObject != null && ScreenObject.activeSelf != active) {
				ScreenObject.SetActive(active);
			}
		} else if (ScreenObject != null && ScreenObject.activeSelf != active) {
			ScreenObject.SetActive(active);
		}
	}

	/// <summary>Restores vanilla screen visibility and raycaster state when LOD is disabled.</summary>
	public void RestoreVanillaVisibility() {
		if (!Owner.IsAlive()) return;

		if (Computer != null) {
			Computer._humanInZone = true;
			if (Computer.Screen != null) {
				Computer.EnableAppropriateScreen();
			}
		} else if (Laptop != null && ScreenObject != null) {
			ScreenObject.SetActive(Laptop.ShowComputerScreen);
		} else if (Tablet != null) {
			Tablet.CheckScreen();
		} else if (IsCustom && ScreenObject != null) {
			ScreenObject.SetActive(CanRenderScreen());
		}

		if (Raycaster != null) {
			Raycaster.enabled = true;
		}
	}

	/// <summary>Resolves the current screen root <see cref="GameObject"/> for this entry.</summary>
	public GameObject ResolveScreenObject() {
		if (IsCustom) return ScreenObject;
		if (Computer != null) return Computer.Screen;
		if (Laptop != null) return Laptop.Screen;
		return Tablet != null ? Tablet.Screen : null;
	}

	/// <summary>Resolves the current <see cref="GraphicRaycaster"/> for this entry.</summary>
	public GraphicRaycaster ResolveRaycaster() {
		if (IsCustom) return Raycaster;
		if (Computer != null) return Computer._GraphicRaycaster;
		if (Laptop != null) return Laptop._graphicRaycaster;
		return ScreenObject != null ? ScreenObject.GetComponent<GraphicRaycaster>() : null;
	}

	/// <summary>Computes the physical size distance multiplier from a screen's world-space <see cref="RectTransform"/>.</summary>
	public static float ComputeSizeScale(RectTransform rectTf) {
		if (rectTf == null) return 1f;
		Rect r = rectTf.rect;
		Vector3 lossy = rectTf.lossyScale;
		return ScreenLodMath.ComputeSizeScale(r.width * lossy.x, r.height * lossy.y);
	}

	/// <summary>Returns <c>true</c> when a custom screen is unoccluded, not hidden in a slot, and passes its predicate.</summary>
	private bool CanRenderCustom() {
		if (Owner.IsOccluded) {
			return false;
		}
		if (Owner is DynamicThing dt && dt.IsHiddenInSlot) {
			return false;
		}
		return CustomCanRender == null
			|| InvokeCustomPredicate(CustomCanRender, defaultResult: false, "canRender");
	}

	/// <summary>Returns <c>true</c> when a <see cref="Computer"/> or <see cref="Assets.Scripts.Objects.Electrical.Console"/> is built, powered, and on.</summary>
	private bool CanRenderComputer() {
		if (Computer.IsOccluded || !Computer.OnOff || !Computer.Powered) {
			return false;
		}
		return Computer is not Assets.Scripts.Objects.Electrical.Console console
			|| console.CurrentBuildStateIndex != 0;
	}

	/// <summary>Returns <c>true</c> when a handheld <see cref="Laptop"/> or <see cref="Tablet"/> is powered, on, and visible.</summary>
	private static bool CanRenderHandheld(PowerTool device) {
		return device != null && !device.IsOccluded && !device.IsHiddenInSlot && device.OnOff && device.Powered;
	}

	/// <summary>Resolves the <see cref="DynamicThing"/> owner for handheld or custom dynamic screens.</summary>
	private DynamicThing ResolveDynamicOwner() {
		if (Tablet != null) return Tablet;
		if (Laptop != null) return Laptop;
		return IsCustom ? Owner as DynamicThing : null;
	}

	/// <summary>Returns <c>true</c> when aim, hand-held status, active UI selection, or custom pinning requires raycasting.</summary>
	private bool ShouldEnableRaycaster(TrackedScreen aimedEntry, float interactDistSq) {
		return (ReferenceEquals(this, aimedEntry) && LastDistSq <= interactDistSq)
			|| IsHeldInLocalHand()
			|| HasActiveUiSelection()
			|| (IsCustom && PinnedLive);
	}

	/// <summary>Invokes an external custom-screen predicate safely so a failing mod callback cannot break other screens.</summary>
	private bool InvokeCustomPredicate(Func<bool> predicate, bool defaultResult, string name) {
		if (predicate == null) return defaultResult;
		try {
			return predicate();
		} catch (Exception ex) {
			string ownerName = Owner != null ? Owner.PrefabName : "unknown";
			InteractiveScreenLodPlugin.Log?.LogWarning($"Custom screen '{name}' callback failed for {ownerName}: {ex.Message}");
			return defaultResult;
		}
	}
}

/// <summary>Orders live-budget candidates by ascending <see cref="TrackedScreen.LiveScore"/>.</summary>
internal sealed class LiveScoreComparer : IComparer<TrackedScreen> {
	/// <summary>Shared stateless instance.</summary>
	public static readonly LiveScoreComparer Instance = new();
	/// <inheritdoc />
	public int Compare(TrackedScreen a, TrackedScreen b) => a.LiveScore.CompareTo(b.LiveScore);
}

/// <summary>Orders first-capture proxy candidates by ascending squared camera distance.</summary>
internal sealed class DistSqComparer : IComparer<TrackedScreen> {
	/// <summary>Shared stateless instance.</summary>
	public static readonly DistSqComparer Instance = new();
	/// <inheritdoc />
	public int Compare(TrackedScreen a, TrackedScreen b) => a.LastDistSq.CompareTo(b.LastDistSq);
}

/// <summary>Orders periodic-refresh proxy candidates by earliest due refresh timestamp.</summary>
internal sealed class RefreshTimeComparer : IComparer<TrackedScreen> {
	/// <summary>Shared stateless instance.</summary>
	public static readonly RefreshTimeComparer Instance = new();
	/// <inheritdoc />
	public int Compare(TrackedScreen a, TrackedScreen b) => a.NextRefreshTime.CompareTo(b.NextRefreshTime);
}
