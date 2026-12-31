// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using Assets.Scripts;
using Assets.Scripts.Objects;
using UnityEngine;
using UnityEngine.UI;

namespace ScreenLod;

/// <summary>
/// Public registration API for opting custom WorldSpace screens into Interactive Screen LOD's
/// live-canvas budget, snapshot proxies, and aim-gated raycasting.
/// </summary>
public static class ScreenLodApi {
	/// <summary>
	/// <c>true</c> when Interactive Screen LOD is active on a non-headless client and enabled in configuration.
	/// </summary>
	public static bool IsActive => !GameManager.IsBatchMode && ScreenLodConfig.Current.Enabled;

	/// <summary>
	/// Registers a custom WorldSpace screen using an integer profile code (friendly to reflection bridges).
	/// </summary>
	/// <param name="owner">Owning <see cref="Thing"/> (structure, device, or handheld item).</param>
	/// <param name="screenObject">Root <see cref="GameObject"/> carrying the WorldSpace <see cref="Canvas"/> and <see cref="RectTransform"/>.</param>
	/// <param name="raycaster">Optional <see cref="GraphicRaycaster"/> to aim-gate. Pass <c>null</c> if the caller manages raycaster state itself.</param>
	/// <param name="profileKind">Integer value of <see cref="ScreenLodCustomProfile"/>.</param>
	/// <param name="eventDriven">When <c>true</c>, captured proxies never wake up for periodic polling and only re-capture on <see cref="NotifyDirty"/> or LOD resolution changes.</param>
	/// <param name="canRender">Optional predicate returning <c>true</c> while the screen is logically powered and visible.</param>
	/// <param name="isPinnedLive">Optional predicate returning <c>true</c> while the screen must stay live (e.g. active browse/edit session).</param>
	/// <returns><c>true</c> if the screen is now tracked by <see cref="ScreenLodManager"/>.</returns>
	public static bool RegisterCustomScreen(
		Thing owner,
		GameObject screenObject,
		GraphicRaycaster raycaster,
		int profileKind,
		bool eventDriven,
		Func<bool> canRender,
		Func<bool> isPinnedLive
	) {
		return ScreenLodManager.RegisterCustom(
			owner,
			screenObject,
			raycaster,
			profileKind,
			eventDriven,
			canRender,
			isPinnedLive
		);
	}

	/// <summary>
	/// Registers a custom WorldSpace screen with a typed <see cref="ScreenLodCustomProfile"/>.
	/// </summary>
	public static bool RegisterCustomScreen(
		Thing owner,
		GameObject screenObject,
		GraphicRaycaster raycaster,
		ScreenLodCustomProfile profile,
		bool eventDriven = false,
		Func<bool> canRender = null,
		Func<bool> isPinnedLive = null
	) {
		return ScreenLodManager.RegisterCustom(
			owner,
			screenObject,
			raycaster,
			(int)profile,
			eventDriven,
			canRender,
			isPinnedLive
		);
	}

	/// <summary>
	/// Unregisters <paramref name="owner"/> from Screen LOD and destroys any allocated snapshot proxy.
	/// </summary>
	public static void Unregister(Thing owner) {
		ScreenLodManager.Unregister(owner);
	}

	/// <summary>
	/// Marks <paramref name="owner"/>'s screen dirty so its visibility, raycaster, and snapshot proxy refresh immediately.
	/// </summary>
	public static void NotifyDirty(Thing owner) {
		ScreenLodManager.NotifyStateChanged(owner);
	}

	/// <summary>
	/// Overrides the <see cref="RectTransform"/> used to frame and place distant snapshot proxies for
	/// <paramref name="owner"/> (for example when an overlay fits a wider physical bezel aperture than the
	/// host's vanilla Canvas). Pass <c>null</c> to revert to the host screen's default Canvas rect.
	/// </summary>
	public static void SetCaptureRect(Thing owner, RectTransform captureRect) {
		ScreenLodManager.SetCaptureRect(owner, captureRect);
	}
}
