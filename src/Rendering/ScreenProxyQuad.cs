// Copyright (c) 2026 Aelita Styles
// SPDX-License-Identifier: MIT

using Assets.Scripts.Objects;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace ScreenLod;

/// <summary>
/// Manages shared-material quad meshes, transforms, and per-renderer <see cref="MaterialPropertyBlock"/>
/// bindings for distant screen snapshot proxies.
/// </summary>
internal static class ScreenProxyQuad {
	// Place proxy quads 0.5 mm proud of the canvas plane in world metres so placement stays invariant
	// across vanilla (~0.001) and custom WorldSpace canvas Z scales (including localScale.z = 1).
	private const float ProxyForwardOffsetMetres = 0.0005f;

	private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
	private static readonly int ColorId = Shader.PropertyToID("_Color");

	private static Mesh _sharedQuadMesh;
	private static Shader _proxyShader;
	private static Material _sharedProxyMaterial;
	private static MaterialPropertyBlock _sharedPropBlock;

	/// <summary>
	/// Lazily creates the proxy quad GameObject and renderer bound to the shared proxy material,
	/// parented alongside <paramref name="parentRect"/> (outside <paramref name="screenObj"/>) and
	/// posed to <paramref name="captureRect"/>.
	/// </summary>
	public static bool EnsureProxyObjects(
		ScreenProxy proxy,
		Thing owner,
		RectTransform parentRect,
		RectTransform captureRect,
		GameObject screenObj
	) {
		Material sharedMat = GetSharedProxyMaterial();
		if (sharedMat == null) {
			return false;
		}

		if (proxy.Go != null && proxy.Renderer != null) {
			if (proxy.Renderer.sharedMaterial != sharedMat) {
				proxy.Renderer.sharedMaterial = sharedMat;
			}
			return true;
		}
		if (proxy.Go != null) {
			Object.Destroy(proxy.Go);
			proxy.Go = null;
			proxy.Renderer = null;
		}

		Transform parent = parentRect.parent != null ? parentRect.parent : owner.ThingTransform;
		GameObject go = new("ScreenLod_Proxy");
		go.transform.SetParent(parent, worldPositionStays: false);
		go.layer = screenObj.layer;

		MeshFilter mf = go.AddComponent<MeshFilter>();
		mf.sharedMesh = GetSharedQuadMesh();

		MeshRenderer mr = go.AddComponent<MeshRenderer>();
		mr.shadowCastingMode = ShadowCastingMode.Off;
		mr.receiveShadows = false;
		mr.lightProbeUsage = LightProbeUsage.Off;
		mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
		mr.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
		mr.sharedMaterial = sharedMat;
		mr.enabled = false;

		go.SetActive(true);
		proxy.Go = go;
		proxy.Renderer = mr;
		proxy.LastAlpha = -1f;
		proxy.LastBoundTexture = null;
		SyncTransform(proxy, captureRect);
		return true;
	}

	/// <summary>
	/// Synchronises the proxy quad's transform, texture, and opacity via a shared <see cref="MaterialPropertyBlock"/>,
	/// and makes the proxy renderer visible.
	/// </summary>
	public static void SyncAndShow(ScreenProxy proxy, RectTransform rectTf, float alpha) {
		if (!CanSyncProxy(proxy, rectTf)) {
			return;
		}

		if (NeedsTransformSync(proxy, rectTf)) {
			SyncTransform(proxy, rectTf);
		}

		if (HasAlphaChanged(proxy.LastAlpha, alpha) || proxy.LastBoundTexture != proxy.Texture) {
			ApplyPropertyBlock(proxy, alpha);
		}

		proxy.SetVisible(true);
	}

	/// <summary>
	/// Clears the proxy renderer's property block when releasing its currently bound texture.
	/// </summary>
	public static void ClearBoundTexture(ScreenProxy proxy) {
		if (proxy.Renderer != null && proxy.LastBoundTexture == proxy.Texture) {
			_sharedPropBlock ??= new MaterialPropertyBlock();
			_sharedPropBlock.Clear();
			proxy.Renderer.SetPropertyBlock(_sharedPropBlock);
		}
		proxy.LastBoundTexture = null;
	}

	/// <summary>
	/// Destroys shared quad mesh, proxy material, and property block resources on session teardown.
	/// </summary>
	public static void ResetSharedResources() {
		if (_sharedQuadMesh != null) {
			Object.Destroy(_sharedQuadMesh);
			_sharedQuadMesh = null;
		}
		if (_sharedProxyMaterial != null) {
			Object.Destroy(_sharedProxyMaterial);
			_sharedProxyMaterial = null;
		}
		_sharedPropBlock = null;
	}

	/// <summary>
	/// Returns <c>true</c> when <paramref name="proxy"/> has valid objects, a texture, and a source rect transform.
	/// </summary>
	private static bool CanSyncProxy(ScreenProxy proxy, RectTransform rectTf) {
		return proxy != null
			&& proxy.Go != null
			&& proxy.Renderer != null
			&& proxy.HasValidTexture
			&& rectTf != null;
	}

	/// <summary>
	/// Returns <c>true</c> when the source screen's pose, rect size, or lossy scale diverged from the proxy quad.
	/// </summary>
	private static bool NeedsTransformSync(ScreenProxy proxy, RectTransform rectTf) {
		if (!proxy.TransformSynced) {
			return true;
		}

		Transform st = rectTf.transform;
		return st.position != proxy.LastSyncPos
			|| st.rotation != proxy.LastSyncRot
			|| rectTf.rect != proxy.LastSyncRect
			|| st.lossyScale != proxy.LastSyncScale;
	}

	/// <summary>
	/// Returns <c>true</c> when opacity changed enough to warrant updating the renderer's property block.
	/// </summary>
	private static bool HasAlphaChanged(float lastAlpha, float alpha) {
		return Mathf.Abs(alpha - lastAlpha) > 0.01f
			|| (alpha <= 0f && lastAlpha > 0f)
			|| (alpha >= 1f && lastAlpha < 1f);
	}

	/// <summary>
	/// Writes the proxy's texture and opacity colour into the shared <see cref="MaterialPropertyBlock"/>.
	/// </summary>
	private static void ApplyPropertyBlock(ScreenProxy proxy, float alpha) {
		_sharedPropBlock ??= new MaterialPropertyBlock();
		_sharedPropBlock.Clear();
		_sharedPropBlock.SetTexture(MainTexId, proxy.Texture);
		_sharedPropBlock.SetColor(ColorId, new Color(1f, 1f, 1f, alpha));
		proxy.Renderer.SetPropertyBlock(_sharedPropBlock);
		proxy.LastAlpha = alpha;
		proxy.LastBoundTexture = proxy.Texture;
	}

	/// <summary>
	/// Aligns the proxy quad's world pose and scale to match <paramref name="rectTf"/>.
	/// </summary>
	private static void SyncTransform(ScreenProxy proxy, RectTransform rectTf) {
		if (proxy.Go == null || rectTf == null) {
			return;
		}

		Rect rect = rectTf.rect;
		Transform st = rectTf.transform;
		Transform pt = proxy.Go.transform;

		Vector3 worldCentre = st.TransformPoint(new Vector3(rect.center.x, rect.center.y, 0f));
		pt.position = worldCentre - st.forward * ProxyForwardOffsetMetres;
		pt.rotation = st.rotation;

		Vector3 lossy = st.lossyScale;
		Vector3 parentScale = pt.parent != null ? pt.parent.lossyScale : Vector3.one;
		float sx = Mathf.Abs(parentScale.x) > 0.0001f ? (rect.width * lossy.x) / parentScale.x : 0f;
		float sy = Mathf.Abs(parentScale.y) > 0.0001f ? (rect.height * lossy.y) / parentScale.y : 0f;
		pt.localScale = new Vector3(sx, sy, 1f);

		proxy.LastSyncPos = st.position;
		proxy.LastSyncRot = st.rotation;
		proxy.LastSyncRect = rect;
		proxy.LastSyncScale = lossy;
		proxy.TransformSynced = true;
	}

	/// <summary>
	/// Returns the shared unit quad mesh facing -Z to match WorldSpace Canvas orientation.
	/// </summary>
	private static Mesh GetSharedQuadMesh() {
		if (_sharedQuadMesh != null) {
			return _sharedQuadMesh;
		}

		Mesh mesh = new() { name = "ScreenLod_ProxyQuad" };
		mesh.vertices = new[] {
			new Vector3(-0.5f, -0.5f, 0f),
			new Vector3( 0.5f, -0.5f, 0f),
			new Vector3( 0.5f,  0.5f, 0f),
			new Vector3(-0.5f,  0.5f, 0f)
		};
		mesh.uv = new[] {
			new Vector2(0f, 0f),
			new Vector2(1f, 0f),
			new Vector2(1f, 1f),
			new Vector2(0f, 1f)
		};
		// Front face normal points towards -Z to match WorldSpace Canvas facing.
		mesh.triangles = new[] { 0, 3, 2, 0, 2, 1 };
		mesh.RecalculateNormals();
		mesh.RecalculateBounds();
		_sharedQuadMesh = mesh;
		return _sharedQuadMesh;
	}

	/// <summary>
	/// Returns the shared unlit UI material used by all proxy quads.
	/// </summary>
	private static Material GetSharedProxyMaterial() {
		if (_sharedProxyMaterial != null) {
			return _sharedProxyMaterial;
		}
		if (_proxyShader == null) {
			_proxyShader = Shader.Find("UI/Default");
		}
		if (_proxyShader == null) {
			return null;
		}
		_sharedProxyMaterial = new Material(_proxyShader) {
			name = "ScreenLod_ProxyMat",
			color = Color.white
		};
		return _sharedProxyMaterial;
	}
}
