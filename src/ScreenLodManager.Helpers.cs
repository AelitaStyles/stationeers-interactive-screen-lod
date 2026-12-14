// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using Assets.Scripts;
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
/// State, query, raycaster, and Unity object helpers for <see cref="ScreenLodManager"/>.
/// </summary>
internal sealed partial class ScreenLodManager {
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
		if (entry.IsCustom) return ScreenLodMath.GetCustomProfile(entry.CustomProfileKind);
		if (entry.Computer != null) return ScreenLodMath.ComputerProfile;
		if (entry.Laptop != null) return ScreenLodMath.LaptopProfile;
		return ScreenLodMath.TabletProfile;
	}

	private static bool CanRenderScreen(TrackedScreen entry) {
		if (entry.IsCustom) {
			if (entry.Owner.IsOccluded) {
				return false;
			}
			if (entry.Owner is DynamicThing dt && dt.IsHiddenInSlot) {
				return false;
			}
			return entry.CustomCanRender == null || entry.CustomCanRender();
		}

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
		DynamicThing held = (DynamicThing)entry.Tablet ?? entry.Laptop ?? (entry.IsCustom ? entry.Owner as DynamicThing : null);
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
		if (entry.Raycaster == null && entry.Tablet != null && entry.ScreenObject != null) {
			entry.Raycaster = entry.ScreenObject.GetComponent<GraphicRaycaster>();
		}
		if (entry.Raycaster == null) return;
		bool enable = entry.CanRender
			&& entry.CurrentLod == ScreenLodBand.InteractiveLive
			&& ((ReferenceEquals(entry, _aimedEntry) && entry.LastDistSq <= InteractRaycastDistSq)
				|| IsHeldInLocalHand(entry)
				|| HasActiveUiSelection(entry)
				|| (entry.IsCustom && entry.PinnedLive));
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
		if (entry.IsCustom) return entry.ScreenObject;
		if (entry.Computer != null) return entry.Computer.Screen;
		if (entry.Laptop != null) return entry.Laptop.Screen;
		return entry.Tablet?.Screen;
	}

	private static GraphicRaycaster ResolveRaycaster(TrackedScreen entry) {
		if (entry.IsCustom) return entry.Raycaster;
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
