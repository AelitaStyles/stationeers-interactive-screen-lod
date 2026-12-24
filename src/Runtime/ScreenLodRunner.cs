// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using UnityEngine;

namespace ScreenLod;

/// <summary>
/// Persistent Unity runner driving <see cref="ScreenLodManager"/>'s per-frame LOD evaluation and
/// <see cref="Camera.onPostRender"/> capture subscription.
/// </summary>
internal sealed class ScreenLodRunner : MonoBehaviour {
	private bool _subscribed;
	private int _coldPhase;
	private Vector3 _lastCamPos;

	/// <summary>Subscribes to <see cref="Camera.onPostRender"/> for two-phase proxy capture.</summary>
	private void OnEnable() {
		if (_subscribed) return;
		_subscribed = true;
		ScreenLodCapturePipeline.SubscribePostRender();
	}

	/// <summary>Unsubscribes from <see cref="Camera.onPostRender"/> when the runner is disabled.</summary>
	private void OnDisable() {
		if (!_subscribed) return;
		_subscribed = false;
		ScreenLodCapturePipeline.UnsubscribePostRender();
	}

	/// <summary>Unsubscribes camera callbacks and releases tracked proxies when the runner is destroyed.</summary>
	private void OnDestroy() {
		_subscribed = false;
		ScreenLodManager.OnRunnerDestroyed(this);
	}

	/// <summary>
	/// Evaluates tiered LOD states, enforces the Live Canvas Budget, and schedules two-phase proxy captures.
	/// </summary>
	private void LateUpdate() {
		ScreenLodEvaluator.TickLateUpdate(ref _lastCamPos, ref _coldPhase);
	}
}
