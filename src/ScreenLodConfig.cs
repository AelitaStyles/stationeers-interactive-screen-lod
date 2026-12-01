// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using Assets.Scripts;
using Assets.Scripts.Serialization;
using BepInEx.Configuration;
using UnityEngine;

namespace ScreenLod;

/// <summary>
/// Binds BepInEx configuration entries and synchronises effective LOD budgets, distances, and
/// proxy resolutions with Stationeers' vanilla graphics settings presets.
/// </summary>
internal static class ScreenLodConfig {
	private static ConfigFile _configFile;
	private static ConfigEntry<bool> _enabled;
	private static ConfigEntry<bool> _followVanillaGraphics;
	private static ConfigEntry<float> _distanceScale;
	private static ConfigEntry<int> _maxLiveScreensOverride;
	private static ConfigEntry<int> _maxCapturesPerFrameOverride;
	private static ConfigEntry<bool> _adaptiveRefreshBackoff;

	public static EffectiveLodSettings Current { get; private set; } = new(
		enabled: true,
		maxLiveScreens: 16,
		maxCapturesPerFrame: 2,
		distanceMultiplier: 1.0f,
		resolutionScale: 1.0f,
		maxLargeProxyResolution: 512,
		adaptiveRefreshBackoff: true
	);

	/// <summary>
	/// Binds configuration entries and computes initial effective settings.
	/// </summary>
	public static void Initialize(ConfigFile config) {
		if (config == null) return;
		Dispose();

		_configFile = config;
		_enabled = config.Bind(
			"General",
			"Enabled",
			defaultValue: true,
			"Enable screen LOD culling and snapshot proxies. Disable for vanilla behaviour."
		);
		_followVanillaGraphics = config.Bind(
			"General",
			"FollowVanillaGraphicsSettings",
			defaultValue: true,
			"Scale live canvas budget, LOD distances, and proxy resolution from vanilla graphics settings."
		);
		_distanceScale = config.Bind(
			"General",
			"DistanceScale",
			defaultValue: 1.0f,
			new ConfigDescription(
				"LOD distance multiplier (stacks with Render Distance when FollowVanillaGraphicsSettings is enabled).",
				new AcceptableValueRange<float>(0.25f, 2.5f)
			)
		);
		_maxLiveScreensOverride = config.Bind(
			"General",
			"MaxLiveScreensOverride",
			defaultValue: 0,
			new ConfigDescription(
				"Max simultaneous live screens before peripheral screens use proxies. 0 = auto from Overall Quality (6-16).",
				new AcceptableValueRange<int>(0, 64)
			)
		);
		_maxCapturesPerFrameOverride = config.Bind(
			"General",
			"MaxCapturesPerFrameOverride",
			defaultValue: 0,
			new ConfigDescription(
				"Max proxy captures per frame. 0 = auto from Overall Quality (1-3).",
				new AcceptableValueRange<int>(0, 8)
			)
		);
		_adaptiveRefreshBackoff = config.Bind(
			"General",
			"AdaptiveRefreshBackoff",
			defaultValue: true,
			"Slow proxy refreshes (2.5 s to 12 s) for unchanged screens."
		);

		_configFile.SettingChanged += OnConfigSettingChanged;
		Recompute(notifyManager: false);
	}

	/// <summary>
	/// Unsubscribes from BepInEx configuration change events.
	/// </summary>
	public static void Dispose() {
		if (_configFile != null) {
			_configFile.SettingChanged -= OnConfigSettingChanged;
			_configFile = null;
		}
	}

	/// <summary>
	/// Recomputes effective LOD settings after Stationeers loads or updates graphics settings.
	/// </summary>
	public static void RefreshFromVanillaSettings() {
		if (GameManager.IsBatchMode) return;
		Recompute(notifyManager: true);
	}

	private static void OnConfigSettingChanged(object sender, SettingChangedEventArgs e) {
		if (GameManager.IsBatchMode) return;
		Recompute(notifyManager: true);
	}

	private static void Recompute(bool notifyManager) {
		bool enabled = _enabled?.Value ?? true;
		bool followVanilla = _followVanillaGraphics?.Value ?? true;
		float userDistScale = _distanceScale?.Value ?? 1.0f;
		int liveOverride = _maxLiveScreensOverride?.Value ?? 0;
		int capturesOverride = _maxCapturesPerFrameOverride?.Value ?? 0;
		bool adaptiveBackoff = _adaptiveRefreshBackoff?.Value ?? true;

		int autoMaxLive = 16;
		int autoMaxCaptures = 2;
		float vanillaDistFactor = 1.0f;
		float resScale = 1.0f;
		int maxLargeRes = 512;

		if (followVanilla && !GameManager.IsBatchMode) {
			Settings.SettingData data = Settings.CurrentData;
			if (!ScreenLodMath.TryResolveQualityBudgets(data?.GraphicQuality, out autoMaxLive, out autoMaxCaptures)) {
				ScreenLodMath.ResolveQualityBudgetsFromLevel(QualitySettings.GetQualityLevel(), out autoMaxLive, out autoMaxCaptures);
			}
			vanillaDistFactor = ScreenLodMath.ResolveRenderDistanceFactor(data?.RenderDistance);
			if (!ScreenLodMath.TryResolveTextureQuality(data?.TextureQuality, out resScale, out maxLargeRes)) {
#pragma warning disable CS0618
				int mipLimit = QualitySettings.masterTextureLimit;
#pragma warning restore CS0618
				ScreenLodMath.ResolveTextureQualityFromMipLimit(mipLimit, out resScale, out maxLargeRes);
			}
		}

		EffectiveLodSettings next = ScreenLodMath.BuildEffectiveSettings(
			enabled: enabled,
			userDistanceScale: userDistScale,
			maxLiveOverride: liveOverride,
			maxCapturesOverride: capturesOverride,
			adaptiveRefreshBackoff: adaptiveBackoff,
			autoMaxLive: autoMaxLive,
			autoMaxCaptures: autoMaxCaptures,
			vanillaDistanceFactor: vanillaDistFactor,
			resolutionScale: resScale,
			maxLargeProxyResolution: maxLargeRes
		);

		EffectiveLodSettings prev = Current;
		Current = next;
		if (notifyManager && !prev.Equals(next)) {
			ScreenLodManager.OnSettingsChanged(prev, next);
		}
	}
}
