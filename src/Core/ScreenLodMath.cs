// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;

namespace ScreenLod;

/// <summary>
/// Immutable snapshot of resolved Screen LOD budgets, distance scaling, and capture quality.
/// </summary>
internal readonly struct EffectiveLodSettings : IEquatable<EffectiveLodSettings> {
	/// <summary>Whether Screen LOD culling and snapshot proxies are enabled.</summary>
	public readonly bool Enabled;
	/// <summary>Maximum number of simultaneous live screens before peripheral screens demote to proxies.</summary>
	public readonly int MaxLiveScreens;
	/// <summary>Maximum number of proxy snapshot captures scheduled per frame.</summary>
	public readonly int MaxCapturesPerFrame;
	/// <summary>Combined distance multiplier from vanilla render distance and user configuration.</summary>
	public readonly float DistanceMultiplier;
	/// <summary>Proxy texture resolution multiplier derived from vanilla texture quality.</summary>
	public readonly float ResolutionScale;
	/// <summary>Upper axis resolution limit for oversized console proxy snapshots.</summary>
	public readonly int MaxLargeProxyResolution;
	/// <summary>Whether unchanged <see cref="ScreenLodBand.ProxyHi"/> screens back off refresh intervals.</summary>
	public readonly bool AdaptiveRefreshBackoff;

	/// <summary>Initialises an immutable snapshot of resolved Screen LOD settings.</summary>
	public EffectiveLodSettings(
		bool enabled,
		int maxLiveScreens,
		int maxCapturesPerFrame,
		float distanceMultiplier,
		float resolutionScale,
		int maxLargeProxyResolution,
		bool adaptiveRefreshBackoff
	) {
		Enabled = enabled;
		MaxLiveScreens = maxLiveScreens;
		MaxCapturesPerFrame = maxCapturesPerFrame;
		DistanceMultiplier = distanceMultiplier;
		ResolutionScale = resolutionScale;
		MaxLargeProxyResolution = maxLargeProxyResolution;
		AdaptiveRefreshBackoff = adaptiveRefreshBackoff;
	}

	/// <inheritdoc />
	public bool Equals(EffectiveLodSettings other) =>
		Enabled == other.Enabled
		&& MaxLiveScreens == other.MaxLiveScreens
		&& MaxCapturesPerFrame == other.MaxCapturesPerFrame
		&& ScreenLodMath.Approximately(DistanceMultiplier, other.DistanceMultiplier)
		&& ScreenLodMath.Approximately(ResolutionScale, other.ResolutionScale)
		&& MaxLargeProxyResolution == other.MaxLargeProxyResolution
		&& AdaptiveRefreshBackoff == other.AdaptiveRefreshBackoff;

	/// <inheritdoc />
	public override bool Equals(object obj) => obj is EffectiveLodSettings other && Equals(other);

	/// <inheritdoc />
	public override int GetHashCode() {
		unchecked {
			int hash = Enabled ? 1 : 0;
			hash = (hash * 397) ^ MaxLiveScreens;
			hash = (hash * 397) ^ MaxCapturesPerFrame;
			hash = (hash * 397) ^ DistanceMultiplier.GetHashCode();
			hash = (hash * 397) ^ ResolutionScale.GetHashCode();
			hash = (hash * 397) ^ MaxLargeProxyResolution;
			hash = (hash * 397) ^ (AdaptiveRefreshBackoff ? 1 : 0);
			return hash;
		}
	}
}

/// <summary>
/// Built-in LOD profiles available when registering custom mod screens via <see cref="ScreenLodApi"/>.
/// </summary>
public enum ScreenLodCustomProfile {
	/// <summary>Standard console distances (5 m / 14 m / 36 m / 64 m) and 256 px proxy.</summary>
	Console = 0,
	/// <summary>Compact machine/appliance monitor (5 m / 12 m / 30 m / 54 m) and 256 px proxy.</summary>
	SmallDevice = 1,
	/// <summary>Handheld tool display (6 m / 14 m / 20 m) and 128 px proxy; pinned live while held.</summary>
	Handheld = 2,
	/// <summary>Compact wall/door panel: proxy-only past 4 m (22 m / 40 m) and 128 px proxy.</summary>
	DoorPanel = 3
}

/// <summary>
/// Discrete level-of-detail bands for managed in-world screens.
/// </summary>
internal enum ScreenLodBand {
	/// <summary>Live canvas eligible for pointer raycasting when aimed, held, or focused.</summary>
	InteractiveLive = 0,
	/// <summary>Live canvas rendered without pointer raycasting.</summary>
	LiveView = 1,
	/// <summary>High-resolution cached snapshot proxy quad.</summary>
	ProxyHi = 2,
	/// <summary>Low-resolution cached snapshot proxy quad that fades out near the cull horizon.</summary>
	ProxyLoFade = 3,
	/// <summary>Both live canvas and snapshot proxy disabled.</summary>
	Culled = 4
}

/// <summary>
/// Distance thresholds, hysteresis, and proxy capture settings for a screen class.
/// </summary>
internal readonly struct LodProfile {
	/// <summary>Base outer distance in metres for <see cref="ScreenLodBand.InteractiveLive"/> (0 disables the band).</summary>
	public readonly float Lod0End;
	/// <summary>Base outer distance in metres for <see cref="ScreenLodBand.LiveView"/>.</summary>
	public readonly float Lod1End;
	/// <summary>Base outer distance in metres for <see cref="ScreenLodBand.ProxyHi"/>.</summary>
	public readonly float Lod2End;
	/// <summary>Base distance in metres where <see cref="ScreenLodBand.ProxyLoFade"/> starts fading to transparent.</summary>
	public readonly float Lod3FadeStart;
	/// <summary>Base outer distance in metres where the screen transitions to <see cref="ScreenLodBand.Culled"/>.</summary>
	public readonly float Lod3End;
	/// <summary>Outward distance padding in metres added to the active band to prevent boundary oscillation.</summary>
	public readonly float Hysteresis;
	/// <summary>Base maximum axis resolution in pixels for <see cref="ScreenLodBand.ProxyHi"/> snapshots.</summary>
	public readonly int ProxyHiRes;
	/// <summary>Base refresh interval in seconds for <see cref="ScreenLodBand.ProxyHi"/> snapshots.</summary>
	public readonly float ProxyHiRefreshSeconds;

	/// <summary>Initialises a distance, hysteresis, and proxy profile for a screen class.</summary>
	public LodProfile(
		float lod0End,
		float lod1End,
		float lod2End,
		float lod3FadeStart,
		float lod3End,
		float hysteresis,
		int proxyHiRes,
		float proxyHiRefreshSeconds
	) {
		Lod0End = lod0End;
		Lod1End = lod1End;
		Lod2End = lod2End;
		Lod3FadeStart = lod3FadeStart;
		Lod3End = lod3End;
		Hysteresis = hysteresis;
		ProxyHiRes = proxyHiRes;
		ProxyHiRefreshSeconds = proxyHiRefreshSeconds;
	}
}

/// <summary>
/// Pure-C# calculations for graphics preset scaling, LOD band hysteresis, live-canvas budget scoring,
/// proxy texture sizing, adaptive refresh backoff, and FNV-1a UI fingerprinting.
/// </summary>
internal static class ScreenLodMath {
	/// <summary>Caps oversized-screen LiveView distance multiplier (~20.3 m at 1x) while keeping up to 3x proxy distance.</summary>
	public const float MaxLiveSizeScale = 1.45f;
	/// <summary>Base maximum axis resolution in pixels for <see cref="ScreenLodBand.ProxyLoFade"/> snapshots.</summary>
	public const int ProxyLoRes = 64;
	/// <summary>Refresh interval in seconds for <see cref="ScreenLodBand.ProxyLoFade"/> snapshots.</summary>
	public const float ProxyLoRefreshSeconds = 8.0f;
	/// <summary>Grazing-angle cosine tolerance (~8.6 degrees past edge-on) for front-facing screen checks.</summary>
	public const float FacingCosTolerance = 0.15f;

	/// <summary>32-bit FNV-1a offset basis.</summary>
	public const uint FnvOffsetBasis = 2166136261u;
	/// <summary>32-bit FNV-1a prime multiplier.</summary>
	public const uint FnvPrime = 16777619u;

	/// <summary>Escalating refresh interval multipliers applied when unchanged screens back off.</summary>
	public static readonly float[] AdaptiveBackoffMultipliers = { 1.0f, 2.0f, 3.4f, 4.8f };

	/// <summary>Default profile for vanilla Computers and Consoles.</summary>
	public static readonly LodProfile ComputerProfile = new(
		lod0End: 5f,
		lod1End: 14f,
		lod2End: 36f,
		lod3FadeStart: 54f,
		lod3End: 64f,
		hysteresis: 1.25f,
		proxyHiRes: 256,
		proxyHiRefreshSeconds: 2.5f
	);

	/// <summary>Default profile for Laptops.</summary>
	public static readonly LodProfile LaptopProfile = new(
		lod0End: 4.5f,
		lod1End: 9f,
		lod2End: 20f,
		lod3FadeStart: 26f,
		lod3End: 32f,
		hysteresis: 0.8f,
		proxyHiRes: 256,
		proxyHiRefreshSeconds: 3.0f
	);

	/// <summary>Default profile for Tablets and handheld displays.</summary>
	public static readonly LodProfile TabletProfile = new(
		lod0End: 0f,
		lod1End: 6f,
		lod2End: 14f,
		lod3FadeStart: 16f,
		lod3End: 20f,
		hysteresis: 0.6f,
		proxyHiRes: 128,
		proxyHiRefreshSeconds: 4.0f
	);

	/// <summary>Profile for compact machine or appliance displays.</summary>
	public static readonly LodProfile SmallDeviceProfile = new(
		lod0End: 5f,
		lod1End: 12f,
		lod2End: 30f,
		lod3FadeStart: 44f,
		lod3End: 54f,
		hysteresis: 1.0f,
		proxyHiRes: 256,
		proxyHiRefreshSeconds: 2.5f
	);

	/// <summary>Profile for compact door and wall panels that switch straight to proxy past 4 m.</summary>
	public static readonly LodProfile DoorPanelProfile = new(
		lod0End: 4f,
		lod1End: 4f,
		lod2End: 22f,
		lod3FadeStart: 32f,
		lod3End: 40f,
		hysteresis: 0.8f,
		proxyHiRes: 128,
		proxyHiRefreshSeconds: 6.0f
	);

	/// <summary>Maps a <see cref="ScreenLodCustomProfile"/> enum value to its <see cref="LodProfile"/>.</summary>
	public static LodProfile GetCustomProfile(int profileKind) {
		return (ScreenLodCustomProfile)profileKind switch {
			ScreenLodCustomProfile.SmallDevice => SmallDeviceProfile,
			ScreenLodCustomProfile.Handheld => TabletProfile,
			ScreenLodCustomProfile.DoorPanel => DoorPanelProfile,
			_ => ComputerProfile
		};
	}

	/// <summary>Returns <c>true</c> when two floats are approximately equal within standard floating-point tolerance.</summary>
	public static bool Approximately(float a, float b) {
		float maxAbs = Math.Max(Math.Abs(a), Math.Abs(b));
		return Math.Abs(b - a) < Math.Max(1e-6f * maxAbs, float.Epsilon * 8f);
	}

	/// <summary>Clamps <paramref name="value"/> to the inclusive range [<paramref name="min"/>, <paramref name="max"/>].</summary>
	public static float Clamp(float value, float min, float max) {
		if (value < min) return min;
		if (value > max) return max;
		return value;
	}

	/// <summary>Clamps <paramref name="value"/> to the inclusive range [<paramref name="min"/>, <paramref name="max"/>].</summary>
	public static int Clamp(int value, int min, int max) {
		if (value < min) return min;
		if (value > max) return max;
		return value;
	}

	/// <summary>Clamps <paramref name="value"/> to <c>[0, 1]</c>.</summary>
	public static float Clamp01(float value) => Clamp(value, 0f, 1f);

	/// <summary>Rounds <paramref name="value"/> to the nearest integer using banker's rounding.</summary>
	public static int RoundToInt(float value) => (int)Math.Round(value, MidpointRounding.ToEven);

	/// <summary>Resolves live-screen and per-frame capture budgets from a vanilla graphics quality preset name.</summary>
	public static bool TryResolveQualityBudgets(string graphicQuality, out int maxLive, out int maxCaptures) {
		if (!string.IsNullOrEmpty(graphicQuality)) {
			if (graphicQuality.Equals("Fastest", StringComparison.OrdinalIgnoreCase)
				|| graphicQuality.Equals("Fast", StringComparison.OrdinalIgnoreCase)) {
				maxLive = 6;
				maxCaptures = 1;
				return true;
			}
			if (graphicQuality.Equals("Simple", StringComparison.OrdinalIgnoreCase)) {
				maxLive = 10;
				maxCaptures = 2;
				return true;
			}
			if (graphicQuality.Equals("Good", StringComparison.OrdinalIgnoreCase)) {
				maxLive = 12;
				maxCaptures = 2;
				return true;
			}
			if (graphicQuality.Equals("Beautiful", StringComparison.OrdinalIgnoreCase)) {
				maxLive = 16;
				maxCaptures = 2;
				return true;
			}
			if (graphicQuality.Equals("Fantastic", StringComparison.OrdinalIgnoreCase)) {
				maxLive = 16;
				maxCaptures = 3;
				return true;
			}
		}

		maxLive = 0;
		maxCaptures = 0;
		return false;
	}

	/// <summary>Resolves live-screen and per-frame capture budgets from a Unity <c>QualitySettings</c> level index.</summary>
	public static void ResolveQualityBudgetsFromLevel(int qualityLevel, out int maxLive, out int maxCaptures) {
		switch (qualityLevel) {
			case 0:
			case 1:
				maxLive = 6;
				maxCaptures = 1;
				break;
			case 2:
				maxLive = 10;
				maxCaptures = 2;
				break;
			case 3:
				maxLive = 12;
				maxCaptures = 2;
				break;
			case 4:
				maxLive = 16;
				maxCaptures = 2;
				break;
			default:
				maxLive = 16;
				maxCaptures = 3;
				break;
		}
	}

	/// <summary>Maps a vanilla render distance setting name to a LOD distance multiplier.</summary>
	public static float ResolveRenderDistanceFactor(string renderDistance) {
		if (string.IsNullOrEmpty(renderDistance)) {
			return 1.0f;
		}
		if (renderDistance.Equals("Lowest", StringComparison.OrdinalIgnoreCase)) return 0.65f;
		if (renderDistance.Equals("Low", StringComparison.OrdinalIgnoreCase)) return 0.80f;
		if (renderDistance.Equals("Medium", StringComparison.OrdinalIgnoreCase)) return 0.90f;
		if (renderDistance.Equals("High", StringComparison.OrdinalIgnoreCase)) return 1.00f;
		if (renderDistance.Equals("Extreme", StringComparison.OrdinalIgnoreCase)) return 1.25f;
		return 1.0f;
	}

	/// <summary>Resolves proxy resolution scale and large-screen cap from a vanilla texture quality preset name.</summary>
	public static bool TryResolveTextureQuality(string textureQuality, out float resScale, out int maxLargeRes) {
		if (!string.IsNullOrEmpty(textureQuality)) {
			if (textureQuality.Equals("Low", StringComparison.OrdinalIgnoreCase)) {
				resScale = 0.50f;
				maxLargeRes = 256;
				return true;
			}
			if (textureQuality.Equals("Medium", StringComparison.OrdinalIgnoreCase)) {
				resScale = 0.75f;
				maxLargeRes = 256;
				return true;
			}
			if (textureQuality.Equals("High", StringComparison.OrdinalIgnoreCase)
				|| textureQuality.Equals("Very High", StringComparison.OrdinalIgnoreCase)) {
				resScale = 1.00f;
				maxLargeRes = 512;
				return true;
			}
		}

		resScale = 0f;
		maxLargeRes = 0;
		return false;
	}

	/// <summary>Resolves proxy resolution scale and large-screen cap from Unity's global texture mipmap limit.</summary>
	public static void ResolveTextureQualityFromMipLimit(int mipLimit, out float resScale, out int maxLargeRes) {
		if (mipLimit >= 2) {
			resScale = 0.50f;
			maxLargeRes = 256;
		} else if (mipLimit == 1) {
			resScale = 0.75f;
			maxLargeRes = 256;
		} else {
			resScale = 1.00f;
			maxLargeRes = 512;
		}
	}

	/// <summary>Combines automatic vanilla budgets with user config overrides into an <see cref="EffectiveLodSettings"/> snapshot.</summary>
	public static EffectiveLodSettings BuildEffectiveSettings(
		bool enabled,
		float userDistanceScale,
		int maxLiveOverride,
		int maxCapturesOverride,
		bool adaptiveRefreshBackoff,
		int autoMaxLive,
		int autoMaxCaptures,
		float vanillaDistanceFactor,
		float resolutionScale,
		int maxLargeProxyResolution
	) {
		float clampedUserDist = Clamp(userDistanceScale, 0.25f, 2.5f);
		int clampedLiveOverride = Clamp(maxLiveOverride, 0, 64);
		int clampedCapturesOverride = Clamp(maxCapturesOverride, 0, 8);

		return new EffectiveLodSettings(
			enabled: enabled,
			maxLiveScreens: clampedLiveOverride > 0 ? clampedLiveOverride : autoMaxLive,
			maxCapturesPerFrame: clampedCapturesOverride > 0 ? clampedCapturesOverride : autoMaxCaptures,
			distanceMultiplier: Clamp(vanillaDistanceFactor * clampedUserDist, 0.2f, 3.0f),
			resolutionScale: resolutionScale,
			maxLargeProxyResolution: maxLargeProxyResolution,
			adaptiveRefreshBackoff: adaptiveRefreshBackoff
		);
	}

	/// <summary>Computes the full <see cref="EffectiveLodSettings"/> from vanilla graphics settings and user overrides.</summary>
	public static EffectiveLodSettings ComputeEffectiveSettings(
		bool enabled,
		bool followVanilla,
		float userDistanceScale,
		int maxLiveOverride,
		int maxCapturesOverride,
		bool adaptiveRefreshBackoff,
		string graphicQuality,
		int fallbackQualityLevel,
		string renderDistance,
		string textureQuality,
		int fallbackMipLimit
	) {
		int autoMaxLive = 16;
		int autoMaxCaptures = 2;
		float vanillaDistFactor = 1.0f;
		float resScale = 1.0f;
		int maxLargeRes = 512;

		if (followVanilla) {
			if (!TryResolveQualityBudgets(graphicQuality, out autoMaxLive, out autoMaxCaptures)) {
				ResolveQualityBudgetsFromLevel(fallbackQualityLevel, out autoMaxLive, out autoMaxCaptures);
			}
			vanillaDistFactor = ResolveRenderDistanceFactor(renderDistance);
			if (!TryResolveTextureQuality(textureQuality, out resScale, out maxLargeRes)) {
				ResolveTextureQualityFromMipLimit(fallbackMipLimit, out resScale, out maxLargeRes);
			}
		}

		return BuildEffectiveSettings(
			enabled,
			userDistanceScale,
			maxLiveOverride,
			maxCapturesOverride,
			adaptiveRefreshBackoff,
			autoMaxLive,
			autoMaxCaptures,
			vanillaDistFactor,
			resScale,
			maxLargeRes
		);
	}

	/// <summary>Evaluates the target <see cref="ScreenLodBand"/> for a screen with distance hysteresis.</summary>
	public static ScreenLodBand ComputeLod(
		LodProfile profile,
		ScreenLodBand current,
		float distSq,
		float liveScale,
		float proxyScale,
		float distMult
	) {
		if (profile.Lod0End > 0f) {
			float l0 = profile.Lod0End * distMult + (current == ScreenLodBand.InteractiveLive ? profile.Hysteresis : 0f);
			if (distSq <= l0 * l0) return ScreenLodBand.InteractiveLive;
		}

		float l1 = profile.Lod1End * liveScale * distMult + (current <= ScreenLodBand.LiveView ? profile.Hysteresis : 0f);
		if (distSq <= l1 * l1) return ScreenLodBand.LiveView;

		float l2 = profile.Lod2End * proxyScale * distMult + (current <= ScreenLodBand.ProxyHi ? profile.Hysteresis : 0f);
		if (distSq <= l2 * l2) return ScreenLodBand.ProxyHi;

		float l3 = profile.Lod3End * proxyScale * distMult + (current <= ScreenLodBand.ProxyLoFade ? profile.Hysteresis : 0f);
		if (distSq <= l3 * l3) return ScreenLodBand.ProxyLoFade;

		return ScreenLodBand.Culled;
	}

	/// <summary>
	/// Returns <c>true</c> when a WorldSpace screen faces the camera within a distance-invariant grazing angle tolerance.
	/// </summary>
	/// <param name="forwardDotToScreen">Dot product of the screen's local +Z forward axis and the camera-to-screen vector.</param>
	/// <param name="distSq">Squared distance between the camera and the screen.</param>
	public static bool IsFacingCamera(float forwardDotToScreen, float distSq) {
		if (forwardDotToScreen >= 0f || distSq <= 0f) {
			return true;
		}
		float toleranceSq = FacingCosTolerance * FacingCosTolerance;
		return (forwardDotToScreen * forwardDotToScreen) < (toleranceSq * distSq);
	}

	/// <summary>Scores a live-view candidate so closer, centred, larger, and already-live screens win the live budget.</summary>
	public static float ComputeLiveScore(float distSq, float viewAlignmentCos, float liveSizeScale, bool wasLive) {
		float cos = viewAlignmentCos > 0f ? viewAlignmentCos : 0f;
		float alignWeight = 0.35f + 0.65f * cos * cos;
		float safeScale = liveSizeScale > 0.01f ? liveSizeScale : 0.01f;
		float hysteresisWeight = wasLive ? 0.85f : 1.0f;
		return (distSq / (alignWeight * safeScale)) * hysteresisWeight;
	}

	/// <summary>Computes the linear fade-out alpha for a <see cref="ScreenLodBand.ProxyLoFade"/> screen.</summary>
	public static float ComputeFadeAlpha(float distSq, float fadeStart, float fadeEnd) {
		if (distSq <= fadeStart * fadeStart) {
			return 1f;
		}
		float dist = (float)Math.Sqrt(distSq);
		return Clamp01(1f - (dist - fadeStart) / Math.Max(0.5f, fadeEnd - fadeStart));
	}

	/// <summary>Computes the physical size distance multiplier (<c>1..3x</c>) for oversized screens.</summary>
	public static float ComputeSizeScale(float worldWidth, float worldHeight) {
		if (float.IsNaN(worldWidth) || float.IsNaN(worldHeight) || float.IsInfinity(worldWidth) || float.IsInfinity(worldHeight)) {
			return 1f;
		}
		float maxDimMetres = Math.Max(Math.Abs(worldWidth), Math.Abs(worldHeight));
		if (maxDimMetres <= 0.55f) return 1f;
		return Clamp(maxDimMetres / 0.50f, 1f, 3.0f);
	}

	/// <summary>Caps the physical size multiplier for <see cref="ScreenLodBand.LiveView"/> promotion.</summary>
	public static float ComputeLiveSizeScale(float physicalSizeScale) =>
		Math.Min(physicalSizeScale, MaxLiveSizeScale);

	/// <summary>Determines the maximum proxy texture axis resolution for a screen in <paramref name="targetLod"/>.</summary>
	public static int ComputeDesiredProxyResolution(
		bool isComputer,
		float physicalSizeScale,
		LodProfile profile,
		ScreenLodBand targetLod,
		EffectiveLodSettings settings
	) {
		if (targetLod == ScreenLodBand.ProxyLoFade) {
			int lo = RoundToInt(ProxyLoRes * settings.ResolutionScale);
			return Clamp(lo, 48, ProxyLoRes);
		}

		int baseHi = (isComputer && physicalSizeScale >= 1.75f)
			? settings.MaxLargeProxyResolution
			: profile.ProxyHiRes;
		int scaledHi = RoundToInt(baseHi * settings.ResolutionScale);
		return Clamp(scaledHi, 64, settings.MaxLargeProxyResolution);
	}

	/// <summary>Computes aspect-preserving proxy texture dimensions from world width and height.</summary>
	public static bool ComputeTargetTextureDimensions(
		float worldW,
		float worldH,
		int maxAxisResolution,
		out int texW,
		out int texH
	) {
		texW = 0;
		texH = 0;
		if (maxAxisResolution < 32
			|| !(worldW >= 0.02f)
			|| !(worldH >= 0.02f)
			|| float.IsInfinity(worldW)
			|| float.IsInfinity(worldH)) {
			return false;
		}

		texW = maxAxisResolution;
		texH = Clamp(RoundToInt(maxAxisResolution * (worldH / worldW)), 32, maxAxisResolution);
		if (worldH > worldW) {
			texH = maxAxisResolution;
			texW = Clamp(RoundToInt(maxAxisResolution * (worldW / worldH)), 32, maxAxisResolution);
		}
		return true;
	}

	/// <summary>Applies adaptive refresh backoff to a proxy capture interval when a screen's UI is unchanged.</summary>
	public static float ComputeBackoffRefreshInterval(
		float baseInterval,
		bool adaptiveBackoffEnabled,
		ScreenLodBand currentLod,
		byte backoffStep
	) {
		int clampedStep = Clamp(backoffStep, 0, AdaptiveBackoffMultipliers.Length - 1);
		float mult = (adaptiveBackoffEnabled && currentLod == ScreenLodBand.ProxyHi)
			? AdaptiveBackoffMultipliers[clampedStep]
			: 1.0f;
		return baseInterval * mult;
	}

	/// <summary>Computes the next proxy refresh delay, returning infinity for event-driven screens.</summary>
	public static float ComputeNextRefreshDelay(
		float baseInterval,
		bool adaptiveBackoffEnabled,
		ScreenLodBand currentLod,
		byte backoffStep,
		bool eventDriven
	) {
		if (eventDriven) {
			return float.PositiveInfinity;
		}
		return ComputeBackoffRefreshInterval(baseInterval, adaptiveBackoffEnabled, currentLod, backoffStep);
	}

	/// <summary>Mixes a 32-bit integer into an FNV-1a UI fingerprint hash.</summary>
	public static uint Mix(uint hash, int value) {
		unchecked {
			uint v = (uint)value;
			hash = (hash ^ (v & 0xFFu)) * FnvPrime;
			hash = (hash ^ ((v >> 8) & 0xFFu)) * FnvPrime;
			hash = (hash ^ ((v >> 16) & 0xFFu)) * FnvPrime;
			hash = (hash ^ ((v >> 24) & 0xFFu)) * FnvPrime;
			return hash;
		}
	}

	/// <summary>Mixes a string into an FNV-1a UI fingerprint hash.</summary>
	public static uint MixString(uint hash, string text) {
		if (string.IsNullOrEmpty(text)) {
			return Mix(hash, 0);
		}
		unchecked {
			int len = text.Length;
			hash = Mix(hash, len);
			for (int i = 0; i < len; i++) {
				uint ch = text[i];
				hash = (hash ^ (ch & 0xFFu)) * FnvPrime;
				hash = (hash ^ ((ch >> 8) & 0xFFu)) * FnvPrime;
			}
			return hash;
		}
	}

	/// <summary>Mixes a millimetre-quantised 3D vector into an FNV-1a UI fingerprint hash.</summary>
	public static uint MixQuantisedVector(uint hash, float x, float y, float z) {
		hash = Mix(hash, RoundToInt(x * 1000f));
		hash = Mix(hash, RoundToInt(y * 1000f));
		hash = Mix(hash, RoundToInt(z * 1000f));
		return hash;
	}
}
