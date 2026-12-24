// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using Xunit;

namespace ScreenLod.Tests;

public sealed class LodBandAndHysteresisTests {
	[Theory]
	[InlineData(0f, (int)ScreenLodBand.InteractiveLive)]
	[InlineData(5.0f, (int)ScreenLodBand.InteractiveLive)]
	[InlineData(5.1f, (int)ScreenLodBand.LiveView)]
	[InlineData(14.0f, (int)ScreenLodBand.LiveView)]
	[InlineData(14.1f, (int)ScreenLodBand.ProxyHi)]
	[InlineData(36.0f, (int)ScreenLodBand.ProxyHi)]
	[InlineData(36.1f, (int)ScreenLodBand.ProxyLoFade)]
	[InlineData(64.0f, (int)ScreenLodBand.ProxyLoFade)]
	[InlineData(64.1f, (int)ScreenLodBand.Culled)]
	public void ComputeLod_ComputerProfile_ApproachingFromCulledUsesExactThresholds(
		float distance,
		int expectedBand
	) {
		ScreenLodBand actual = ScreenLodMath.ComputeLod(
			ScreenLodMath.ComputerProfile,
			current: ScreenLodBand.Culled,
			distSq: distance * distance,
			liveScale: 1f,
			proxyScale: 1f,
			distMult: 1f
		);

		Assert.Equal((ScreenLodBand)expectedBand, actual);
	}

	[Fact]
	public void ComputeLod_HysteresisPreventsRapidOscillationAtEveryBoundary() {
		LodProfile profile = ScreenLodMath.ComputerProfile; // hysteresis = 1.25 m

		// InteractiveLive (5 m) -> stays InteractiveLive up to 6.25 m, drops to LiveView at 6.3 m.
		Assert.Equal(
			ScreenLodBand.InteractiveLive,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.InteractiveLive, 6.25f * 6.25f, 1f, 1f, 1f)
		);
		Assert.Equal(
			ScreenLodBand.LiveView,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.InteractiveLive, 6.3f * 6.3f, 1f, 1f, 1f)
		);
		// Once in LiveView, moving back to 5.5 m stays in LiveView (must cross <= 5.0 m to promote).
		Assert.Equal(
			ScreenLodBand.LiveView,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.LiveView, 5.5f * 5.5f, 1f, 1f, 1f)
		);

		// LiveView (14 m) -> stays LiveView up to 15.25 m, drops to ProxyHi at 15.3 m.
		Assert.Equal(
			ScreenLodBand.LiveView,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.LiveView, 15.25f * 15.25f, 1f, 1f, 1f)
		);
		Assert.Equal(
			ScreenLodBand.ProxyHi,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.LiveView, 15.3f * 15.3f, 1f, 1f, 1f)
		);

		// ProxyHi (36 m) -> stays ProxyHi up to 37.25 m, drops to ProxyLoFade at 37.3 m.
		Assert.Equal(
			ScreenLodBand.ProxyHi,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.ProxyHi, 37.25f * 37.25f, 1f, 1f, 1f)
		);
		Assert.Equal(
			ScreenLodBand.ProxyLoFade,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.ProxyHi, 37.3f * 37.3f, 1f, 1f, 1f)
		);

		// ProxyLoFade (64 m) -> stays ProxyLoFade up to 65.25 m, culls at 65.3 m.
		Assert.Equal(
			ScreenLodBand.ProxyLoFade,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.ProxyLoFade, 65.25f * 65.25f, 1f, 1f, 1f)
		);
		Assert.Equal(
			ScreenLodBand.Culled,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.ProxyLoFade, 65.3f * 65.3f, 1f, 1f, 1f)
		);
	}

	[Fact]
	public void ComputeLod_TabletProfile_SkipsInteractiveLiveBand() {
		// TabletProfile has Lod0End = 0, so even at 0 m it resolves to LiveView (hand-held pinning is handled separately).
		ScreenLodBand atZero = ScreenLodMath.ComputeLod(
			ScreenLodMath.TabletProfile,
			current: ScreenLodBand.Culled,
			distSq: 0f,
			liveScale: 1f,
			proxyScale: 1f,
			distMult: 1f
		);

		Assert.Equal(ScreenLodBand.LiveView, atZero);
	}

	[Fact]
	public void ComputeLod_ScalesLiveAndProxyBandsIndependentlyForOversizedScreens() {
		LodProfile profile = ScreenLodMath.ComputerProfile;
		float physicalScale = ScreenLodMath.ComputeSizeScale(1.5f, 0.8f); // 3.0x (clamped)
		float liveScale = ScreenLodMath.ComputeLiveSizeScale(physicalScale); // 1.45x cap

		Assert.Equal(3.0f, physicalScale, precision: 4);
		Assert.Equal(ScreenLodMath.MaxLiveSizeScale, liveScale, precision: 4);

		// LiveView cap is 14 * 1.45 = 20.3 m (not 14 * 3.0 = 42 m).
		Assert.Equal(
			ScreenLodBand.LiveView,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.Culled, 20.0f * 20.0f, liveScale, physicalScale, 1f)
		);
		Assert.Equal(
			ScreenLodBand.ProxyHi,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.Culled, 21.0f * 21.0f, liveScale, physicalScale, 1f)
		);

		// ProxyHi extends to 36 * 3.0 = 108 m.
		Assert.Equal(
			ScreenLodBand.ProxyHi,
			ScreenLodMath.ComputeLod(profile, ScreenLodBand.Culled, 105.0f * 105.0f, liveScale, physicalScale, 1f)
		);
	}

	[Fact]
	public void ComputeFadeAlpha_RampsLinearlyFromOneToZeroAcrossFadeRange() {
		Assert.Equal(1.0f, ScreenLodMath.ComputeFadeAlpha(50f * 50f, 54f, 64f), precision: 4);
		Assert.Equal(1.0f, ScreenLodMath.ComputeFadeAlpha(54f * 54f, 54f, 64f), precision: 4);
		Assert.Equal(0.5f, ScreenLodMath.ComputeFadeAlpha(59f * 59f, 54f, 64f), precision: 4);
		Assert.Equal(0.0f, ScreenLodMath.ComputeFadeAlpha(64f * 64f, 54f, 64f), precision: 4);
		Assert.Equal(0.0f, ScreenLodMath.ComputeFadeAlpha(80f * 80f, 54f, 64f), precision: 4);
	}

	[Theory]
	[InlineData(0.30f, 0.25f, 1.0f)]
	[InlineData(0.55f, 0.40f, 1.0f)]
	[InlineData(1.00f, 0.50f, 2.0f)]
	[InlineData(2.50f, 1.00f, 3.0f)]
	[InlineData(float.NaN, 1.00f, 1.0f)]
	[InlineData(1.00f, float.PositiveInfinity, 1.0f)]
	public void ComputeSizeScale_ClampsBetweenOneAndThree(float worldW, float worldH, float expected) {
		float scale = ScreenLodMath.ComputeSizeScale(worldW, worldH);

		Assert.Equal(expected, scale, precision: 4);
	}

	[Fact]
	public void ComputeBackoffRefreshInterval_AppliesMultipliersOnlyForProxyHiWhenEnabled() {
		float baseInterval = 2.5f;

		Assert.Equal(2.5f, ScreenLodMath.ComputeBackoffRefreshInterval(baseInterval, true, ScreenLodBand.ProxyHi, 0), precision: 4);
		Assert.Equal(5.0f, ScreenLodMath.ComputeBackoffRefreshInterval(baseInterval, true, ScreenLodBand.ProxyHi, 1), precision: 4);
		Assert.Equal(8.5f, ScreenLodMath.ComputeBackoffRefreshInterval(baseInterval, true, ScreenLodBand.ProxyHi, 2), precision: 4);
		Assert.Equal(12.0f, ScreenLodMath.ComputeBackoffRefreshInterval(baseInterval, true, ScreenLodBand.ProxyHi, 3), precision: 4);
		// Steps beyond array length clamp to maximum step.
		Assert.Equal(12.0f, ScreenLodMath.ComputeBackoffRefreshInterval(baseInterval, true, ScreenLodBand.ProxyHi, 10), precision: 4);

		// Disabled backoff or ProxyLoFade stays at 1x.
		Assert.Equal(2.5f, ScreenLodMath.ComputeBackoffRefreshInterval(baseInterval, false, ScreenLodBand.ProxyHi, 3), precision: 4);
		Assert.Equal(8.0f, ScreenLodMath.ComputeBackoffRefreshInterval(8.0f, true, ScreenLodBand.ProxyLoFade, 3), precision: 4);
	}

	[Fact]
	public void ComputeNextRefreshDelay_EventDrivenReturnsInfinity() {
		Assert.True(float.IsPositiveInfinity(
			ScreenLodMath.ComputeNextRefreshDelay(2.5f, true, ScreenLodBand.ProxyHi, 0, eventDriven: true)
		));
		Assert.Equal(
			5.0f,
			ScreenLodMath.ComputeNextRefreshDelay(2.5f, true, ScreenLodBand.ProxyHi, 1, eventDriven: false),
			precision: 4
		);
	}

	[Fact]
	public void CustomProfiles_DoorPanelDropsDirectlyToProxyPastFourMetres() {
		LodProfile door = ScreenLodMath.GetCustomProfile((int)ScreenLodCustomProfile.DoorPanel);
		Assert.Equal(
			ScreenLodBand.InteractiveLive,
			ScreenLodMath.ComputeLod(door, ScreenLodBand.Culled, 3.5f * 3.5f, 1f, 1f, 1f)
		);
		Assert.Equal(
			ScreenLodBand.ProxyHi,
			ScreenLodMath.ComputeLod(door, ScreenLodBand.Culled, 4.5f * 4.5f, 1f, 1f, 1f)
		);
		Assert.Equal(128, door.ProxyHiRes);

		LodProfile smallDevice = ScreenLodMath.GetCustomProfile((int)ScreenLodCustomProfile.SmallDevice);
		Assert.Equal(ScreenLodMath.SmallDeviceProfile.Lod3End, smallDevice.Lod3End);
		Assert.Equal(ScreenLodMath.TabletProfile.Lod3End, ScreenLodMath.GetCustomProfile((int)ScreenLodCustomProfile.Handheld).Lod3End);
		Assert.Equal(ScreenLodMath.ComputerProfile.Lod3End, ScreenLodMath.GetCustomProfile((int)ScreenLodCustomProfile.Console).Lod3End);
	}

	[Theory]
	[InlineData(0.5f, 1.0f, true)]
	[InlineData(50.0f, 50.0f, true)]
	[InlineData(0.0f, 20.0f, true)]
	[InlineData(-0.10f, 1.0f, true)]
	[InlineData(-5.0f, 50.0f, true)]
	[InlineData(-0.20f, 1.0f, false)]
	[InlineData(-10.0f, 50.0f, false)]
	[InlineData(-0.10f, 0.5f, false)]
	public void IsFacingCamera_AppliesDistanceInvariantGrazingTolerance(
		float forwardDotToScreen,
		float distance,
		bool expectedFacing
	) {
		Assert.Equal(expectedFacing, ScreenLodMath.IsFacingCamera(forwardDotToScreen, distance * distance));
	}
}
