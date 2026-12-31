// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using System;
using Assets.Scripts.Objects;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ScreenLod;

/// <summary>
/// Holds the snapshot quad, renderer, and depthless off-screen <see cref="RenderTexture"/> for a single tracked screen.
/// </summary>
internal sealed class ScreenProxy {
	/// <summary>Proxy quad object.</summary>
	public GameObject Go;
	/// <summary>Renderer of the proxy quad.</summary>
	public MeshRenderer Renderer;
	/// <summary>Snapshot texture, or null when none is held.</summary>
	public RenderTexture Texture;
	/// <summary>Texture last written to the renderer, to avoid redundant updates.</summary>
	public Texture LastBoundTexture;
	/// <summary>Width of Texture in pixels.</summary>
	public int TextureWidth;
	/// <summary>Height of Texture in pixels.</summary>
	public int TextureHeight;
	/// <summary>Opacity last applied to the renderer.</summary>
	public float LastAlpha = -1f;
	/// <summary>Whether the quad pose matches the source screen.</summary>
	public bool TransformSynced;
	/// <summary>Source position at the last pose sync.</summary>
	public Vector3 LastSyncPos;
	/// <summary>Source rotation at the last pose sync.</summary>
	public Quaternion LastSyncRot;
	/// <summary>Source rect (position and size) at the last pose sync.</summary>
	public Rect LastSyncRect;
	/// <summary>Source lossy scale at the last pose sync.</summary>
	public Vector3 LastSyncScale;

	/// <summary>
	/// Returns <c>true</c> when the proxy owns a created GPU render texture.
	/// </summary>
	public bool HasValidTexture => Texture != null && Texture.IsCreated();

	/// <summary>
	/// Returns <c>true</c> when the proxy has both a live quad renderer and a valid GPU render texture.
	/// </summary>
	public bool IsReady => HasValidTexture && Go != null && Renderer != null;

	/// <summary>
	/// Toggles proxy quad visibility via <see cref="MeshRenderer.enabled"/> to avoid GameObject hierarchy churn.
	/// </summary>
	public void SetVisible(bool visible) {
		if (Go == null || Renderer == null) return;
		if (visible) {
			if (!Go.activeSelf) {
				Go.SetActive(true);
			}
			if (!Renderer.enabled) {
				Renderer.enabled = true;
			}
		} else if (Renderer.enabled) {
			Renderer.enabled = false;
		}
	}
}

/// <summary>
/// Manages off-screen orthographic snapshot capture and render texture lifecycle for distant or
/// budget-demoted WorldSpace screens.
/// </summary>
internal static class ScreenProxyRenderer {
	/// <summary>
	/// Computes the target pixel dimensions for a screen snapshot while preserving physical aspect ratio.
	/// </summary>
	public static bool ComputeTargetDimensions(RectTransform rectTf, int maxAxisResolution, out int texW, out int texH, out float worldW, out float worldH) {
		texW = 0;
		texH = 0;
		worldW = 0f;
		worldH = 0f;
		if (rectTf == null || maxAxisResolution < 32) {
			return false;
		}

		Rect rect = rectTf.rect;
		Vector3 lossy = rectTf.lossyScale;
		worldW = Mathf.Abs(rect.width * lossy.x);
		worldH = Mathf.Abs(rect.height * lossy.y);
		return ScreenLodMath.ComputeTargetTextureDimensions(worldW, worldH, maxAxisResolution, out texW, out texH);
	}

	/// <summary>
	/// Captures an already-active, layout-ready <paramref name="screenObj"/> framed by
	/// <paramref name="captureRect"/> into <paramref name="proxy"/>'s depthless
	/// <see cref="RenderTexture"/> via a pooled temporary depth target.
	/// </summary>
	public static bool CapturePrepared(
		ScreenProxy proxy,
		Thing owner,
		RectTransform parentRect,
		RectTransform captureRect,
		GameObject screenObj,
		int resolution
	) {
		if (!CanCapture(proxy, owner, captureRect, screenObj) || parentRect == null) {
			return false;
		}

		if (!ComputeTargetDimensions(captureRect, resolution, out int texW, out int texH, out float worldW, out float worldH)) {
			return false;
		}

		if (!ScreenProxyQuad.EnsureProxyObjects(proxy, owner, parentRect, captureRect, screenObj)) {
			return false;
		}

		ScreenCaptureCamera.EnsureReady();
		if (!EnsureRenderTexture(proxy, owner, texW, texH, out bool allocatedNewTexture)) {
			return false;
		}

		return RenderAndCopyToProxy(proxy, owner, captureRect, screenObj, texW, texH, worldW, worldH, allocatedNewTexture);
	}

	/// <summary>
	/// Hides the proxy quad and frees its GPU render texture.
	/// </summary>
	public static void HideAndRelease(ScreenProxy proxy) {
		if (proxy == null) return;
		proxy.SetVisible(false);
		ReleaseTexture(proxy);
	}

	/// <summary>
	/// Releases the render texture owned by <paramref name="proxy"/>.
	/// </summary>
	public static void ReleaseTexture(ScreenProxy proxy) {
		if (proxy == null || proxy.Texture == null) return;
		ScreenProxyQuad.ClearBoundTexture(proxy);
		if (RenderTexture.active == proxy.Texture) {
			RenderTexture.active = null;
		}
		proxy.Texture.Release();
		Object.Destroy(proxy.Texture);
		proxy.Texture = null;
		proxy.TextureWidth = 0;
		proxy.TextureHeight = 0;
	}

	/// <summary>
	/// Destroys all per-screen Unity objects allocated for <paramref name="proxy"/>.
	/// </summary>
	public static void Destroy(ScreenProxy proxy) {
		if (proxy == null) return;
		ReleaseTexture(proxy);
		if (proxy.Go != null) {
			Object.Destroy(proxy.Go);
			proxy.Go = null;
			proxy.Renderer = null;
		}
	}

	/// <summary>
	/// Destroys shared capture camera, quad mesh, proxy material, and fingerprint buffers on session teardown.
	/// </summary>
	public static void ResetSharedResources() {
		ScreenUiFingerprint.ResetSharedResources();
		ScreenProxyQuad.ResetSharedResources();
		ScreenCaptureCamera.Reset();
	}

	/// <summary>
	/// Validates that all required capture inputs exist and the screen is active in the hierarchy.
	/// </summary>
	private static bool CanCapture(ScreenProxy proxy, Thing owner, RectTransform rectTf, GameObject screenObj) {
		return proxy != null
			&& owner != null
			&& rectTf != null
			&& screenObj != null
			&& screenObj.activeInHierarchy;
	}

	/// <summary>
	/// Reuses or allocates a depthless <see cref="RenderTexture"/> matching <paramref name="texW"/> x <paramref name="texH"/>.
	/// </summary>
	private static bool EnsureRenderTexture(ScreenProxy proxy, Thing owner, int texW, int texH, out bool allocatedNewTexture) {
		allocatedNewTexture = false;
		if (proxy.HasValidTexture && proxy.TextureWidth == texW && proxy.TextureHeight == texH) {
			return true;
		}

		ReleaseTexture(proxy);
		RenderTexture rt = new(texW, texH, 0, RenderTextureFormat.ARGB32) {
			filterMode = FilterMode.Bilinear,
			wrapMode = TextureWrapMode.Clamp,
			useMipMap = false,
			autoGenerateMips = false,
			name = $"ScreenLod_Proxy_{owner.ReferenceId}_{texW}x{texH}"
		};
		if (!rt.Create()) {
			Object.Destroy(rt);
			return false;
		}

		proxy.Texture = rt;
		proxy.TextureWidth = texW;
		proxy.TextureHeight = texH;
		proxy.LastBoundTexture = null;
		allocatedNewTexture = true;
		return true;
	}

	/// <summary>
	/// Renders <paramref name="screenObj"/> into a temporary depth target and copies the colour result into <paramref name="proxy"/>.
	/// </summary>
	private static bool RenderAndCopyToProxy(
		ScreenProxy proxy,
		Thing owner,
		RectTransform rectTf,
		GameObject screenObj,
		int texW,
		int texH,
		float worldW,
		float worldH,
		bool allocatedNewTexture
	) {
		bool wasRendererEnabled = proxy.Renderer != null && proxy.Renderer.enabled;
		RenderTexture prevRt = RenderTexture.active;
		RenderTexture tempRt = RenderTexture.GetTemporary(texW, texH, 16, RenderTextureFormat.ARGB32);

		try {
			if (wasRendererEnabled) {
				proxy.Renderer.enabled = false;
			}

			ScreenCaptureCamera.RenderRect(rectTf, screenObj, worldW, worldH, tempRt);
			CopyRenderTexture(tempRt, proxy.Texture);
			return true;
		} catch (Exception ex) {
			if (allocatedNewTexture) {
				ReleaseTexture(proxy);
			}
			InteractiveScreenLodPlugin.Log?.LogWarning($"Screen proxy capture failed for {owner.PrefabName}: {ex.Message}");
			return false;
		} finally {
			ScreenCaptureCamera.ClearTarget();
			RenderTexture.active = prevRt;
			RenderTexture.ReleaseTemporary(tempRt);
			if (wasRendererEnabled && proxy.Renderer != null) {
				proxy.Renderer.enabled = true;
			}
		}
	}

	/// <summary>
	/// Copies <paramref name="source"/> into <paramref name="destination"/> using direct GPU copy when supported.
	/// </summary>
	private static void CopyRenderTexture(RenderTexture source, RenderTexture destination) {
		if ((SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) != 0) {
			Graphics.CopyTexture(source, 0, 0, destination, 0, 0);
		} else {
			Graphics.Blit(source, destination);
		}
	}
}

/// <summary>
/// Owns the shared lightweight forward orthographic camera used to capture WorldSpace UI snapshots.
/// </summary>
internal static class ScreenCaptureCamera {
	private static Camera _captureCam;

	/// <summary>Lazily creates the shared off-screen forward orthographic capture camera.</summary>
	public static void EnsureReady() {
		if (_captureCam != null) return;
		GameObject camGo = new("ScreenLod_CaptureCam");
		Object.DontDestroyOnLoad(camGo);
		Camera cam = camGo.AddComponent<Camera>();
		cam.enabled = false;
		cam.clearFlags = CameraClearFlags.SolidColor;
		cam.backgroundColor = new Color(0.055f, 0.06f, 0.07f, 1f);
		cam.renderingPath = RenderingPath.Forward;
		cam.useOcclusionCulling = false;
		cam.depthTextureMode = DepthTextureMode.None;
		cam.allowHDR = false;
		cam.allowMSAA = false;
		_captureCam = cam;
	}

	/// <summary>Positions the capture camera in front of <paramref name="rectTf"/> and renders into <paramref name="target"/>.</summary>
	public static void RenderRect(
		RectTransform rectTf,
		GameObject screenObj,
		float worldW,
		float worldH,
		RenderTexture target
	) {
		Rect rect = rectTf.rect;
		Vector3 centreWorld = rectTf.TransformPoint(new Vector3(rect.center.x, rect.center.y, 0f));
		Vector3 screenForward = rectTf.forward;
		Vector3 screenUp = rectTf.up;

		_captureCam.transform.SetPositionAndRotation(
			centreWorld - screenForward * 0.08f,
			Quaternion.LookRotation(screenForward, screenUp)
		);
		_captureCam.orthographic = true;
		_captureCam.orthographicSize = worldH * 0.5f;
		_captureCam.aspect = worldW / worldH;
		_captureCam.nearClipPlane = 0.005f;
		_captureCam.farClipPlane = 0.16f;
		_captureCam.cullingMask = 1 << screenObj.layer;
		_captureCam.targetTexture = target;
		_captureCam.Render();
	}

	/// <summary>Detaches any active render target from the capture camera.</summary>
	public static void ClearTarget() {
		if (_captureCam != null) {
			_captureCam.targetTexture = null;
		}
	}

	/// <summary>Destroys the shared capture camera on session teardown.</summary>
	public static void Reset() {
		if (_captureCam != null) {
			Object.Destroy(_captureCam.gameObject);
			_captureCam = null;
		}
	}
}
