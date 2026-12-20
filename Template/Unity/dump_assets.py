#!/usr/bin/env python3
# Copyright (c) 2026 Aelita Styles
# SPDX-License-Identifier: MIT
"""Extract Stationeers Unity assets into Assets/Raw/ using UnityPy and headless Blender.

Supports:
- Prefabs (GameObject hierarchies -> reconstructed .blend + textures + referenced audio)
- AudioClips (decoded .wav / .ogg into Assets/Raw/Audio/)
- Standalone Texture2D (.png) and Mesh (.obj) assets
"""

import argparse
import fnmatch
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile

try:
	import UnityPy
	from UnityPy.export import MeshExporter
except ImportError:
	raise SystemExit("Error: UnityPy is required (pip install UnityPy).")


TEX_PROPS = (
	"_MainTex",
	"_BumpMap",
	"_EmissionMap",
	"_MetallicGlossMap",
	"_OcclusionMap",
)


def sanitize_name(name, fallback="unnamed"):
	"""Return a filesystem-safe asset name."""
	cleaned = re.sub(r"[^A-Za-z0-9._-]+", "_", (name or "").strip()).strip("._")
	return cleaned or fallback


def name_matches(name, query):
	"""Case-insensitive glob (if wildcards present) or substring match against one query or a list of queries."""
	if not name:
		return False
	queries = [query] if isinstance(query, str) else list(query)
	n = name.lower()
	for raw in queries:
		q = raw.lower()
		if any(ch in q for ch in ("*", "?", "[")):
			if fnmatch.fnmatchcase(n, q):
				return True
		elif q in n:
			return True
	return False


def load_game_environment(game_data_dir):
	"""Load Stationeers serialised asset files into a single UnityPy Environment."""
	env = UnityPy.Environment()
	env.path = game_data_dir
	candidates = []

	for entry in sorted(os.listdir(game_data_dir)):
		full = os.path.join(game_data_dir, entry)
		if not os.path.isfile(full):
			continue
		if entry.endswith(".assets") or entry == "globalgamemanagers":
			candidates.append(full)
		elif re.fullmatch(r"level\d+", entry):
			candidates.append(full)

	for path in candidates:
		try:
			env.load_file(path)
		except Exception as ex:
			print(f"[dump_assets] Warning: skipped {os.path.basename(path)}: {ex}", file=sys.stderr)

	return env


def vec3_list(v, default=(0.0, 0.0, 0.0)):
	"""Convert a Unity Vector3-like object to a 3-float list."""
	if v is None:
		return list(default)
	return [float(v.x), float(v.y), float(v.z)]


def quat_list(q):
	"""Convert a Unity Quaternion-like object to an [x, y, z, w] float list."""
	if q is None:
		return [0.0, 0.0, 0.0, 1.0]
	return [float(q.x), float(q.y), float(q.z), float(q.w)]


def obj_key(pptr):
	"""Return a stable '<assets_file>:<path_id>' key for deduplicating Unity PPtr references."""
	af = getattr(pptr, "assets_file", None)
	af_name = getattr(af, "name", "") if af else ""
	return f"{af_name}:{pptr.path_id}"


def iter_matching_objects(env, type_name, query):
	"""Yield (name, obj_data) pairs for objects of type_name matching query, deduplicated by name."""
	seen = set()
	for obj in env.objects:
		if obj.type.name != type_name:
			continue
		try:
			data = obj.read()
		except Exception:
			continue
		name = getattr(data, "m_Name", None)
		if not name_matches(name, query):
			continue
		key = name.lower()
		if key in seen:
			continue
		seen.add(key)
		yield name, data


def save_texture(tex_pptr, textures_dir, saved_cache):
	"""Export a Texture2D PPtr to PNG and return its absolute path, or None."""
	if not tex_pptr or not tex_pptr.path_id:
		return None
	key = obj_key(tex_pptr)
	if key in saved_cache:
		return saved_cache[key]

	try:
		tex = tex_pptr.read()
	except Exception:
		saved_cache[key] = None
		return None

	if type(tex).__name__ != "Texture2D":
		saved_cache[key] = None
		return None

	os.makedirs(textures_dir, exist_ok=True)
	stem = sanitize_name(getattr(tex, "m_Name", None), f"tex_{tex_pptr.path_id}")
	out_path = os.path.abspath(os.path.join(textures_dir, f"{stem}.png"))

	if not os.path.exists(out_path):
		try:
			img = tex.image
			if img is None:
				saved_cache[key] = None
				return None
			img.save(out_path)
		except Exception as ex:
			print(f"[dump_assets] Warning: could not export texture '{stem}': {ex}", file=sys.stderr)
			saved_cache[key] = None
			return None

	saved_cache[key] = out_path
	return out_path


def extract_material(mat_pptr, textures_dir, materials_by_id, tex_cache):
	"""Extract material properties and export referenced textures."""
	if not mat_pptr or not mat_pptr.path_id:
		return None
	key = obj_key(mat_pptr)
	if key in materials_by_id:
		return key

	try:
		mat = mat_pptr.read()
	except Exception:
		return None

	info = {
		"id": key,
		"name": getattr(mat, "m_Name", None) or f"Material_{mat_pptr.path_id}",
		"color": None,
		"emission_color": None,
		"metallic": None,
		"smoothness": None,
		"textures": {},
	}

	sp = getattr(mat, "m_SavedProperties", None)
	if sp is not None:
		for prop_name, col in getattr(sp, "m_Colors", []) or []:
			if prop_name == "_Color":
				info["color"] = [float(col.r), float(col.g), float(col.b), float(col.a)]
			elif prop_name == "_EmissionColor":
				info["emission_color"] = [float(col.r), float(col.g), float(col.b), float(col.a)]

		for prop_name, val in getattr(sp, "m_Floats", []) or []:
			if prop_name == "_Metallic":
				info["metallic"] = float(val)
			elif prop_name == "_Glossiness":
				info["smoothness"] = float(val)

		for prop_name, tex_env in getattr(sp, "m_TexEnvs", []) or []:
			if prop_name in TEX_PROPS and getattr(tex_env, "m_Texture", None):
				tex_path = save_texture(tex_env.m_Texture, textures_dir, tex_cache)
				if tex_path:
					info["textures"][prop_name] = tex_path

	materials_by_id[key] = info
	return key


def extract_mesh(mesh_pptr, meshes_by_id, raw_mesh_cache):
	"""Extract vertex/normal/UV/submesh data from a Unity Mesh PPtr."""
	if not mesh_pptr or not mesh_pptr.path_id:
		return None
	key = obj_key(mesh_pptr)
	if key in meshes_by_id:
		return key

	try:
		mesh = mesh_pptr.read()
		handler = MeshExporter.MeshHandler(mesh)
		handler.process()
	except Exception as ex:
		print(f"[dump_assets] Warning: could not process mesh {key}: {ex}", file=sys.stderr)
		return None

	verts = [[float(v[0]), float(v[1]), float(v[2])] for v in (handler.m_Vertices or [])]
	if not verts:
		return None

	normals = [[float(n[0]), float(n[1]), float(n[2])] for n in (handler.m_Normals or [])]
	uv0 = [[float(uv[0]), float(uv[1])] for uv in (handler.m_UV0 or [])]

	submeshes = []
	for sub in handler.get_triangles() or []:
		submeshes.append([[int(t[0]), int(t[1]), int(t[2])] for t in sub])

	meshes_by_id[key] = {
		"id": key,
		"name": getattr(mesh, "m_Name", None) or f"Mesh_{mesh_pptr.path_id}",
		"vertices": verts,
		"normals": normals,
		"uv0": uv0,
		"submeshes": submeshes,
	}
	raw_mesh_cache[key] = mesh
	return key


def save_audio_clip(clip, audio_dir, exported_clips):
	"""Decode an AudioClip via UnityPy and write its audio file(s) to audio_dir."""
	clip_name = sanitize_name(getattr(clip, "m_Name", None), "audio_clip")
	if clip_name.lower() in exported_clips:
		return []

	try:
		samples = clip.samples
	except Exception as ex:
		print(f"[dump_assets] Warning: could not decode AudioClip '{clip_name}': {ex}", file=sys.stderr)
		return []

	if not samples:
		return []

	os.makedirs(audio_dir, exist_ok=True)
	written = []
	for sample_name, raw_bytes in samples.items():
		ext = os.path.splitext(sample_name)[1] or ".wav"
		stem = sanitize_name(os.path.splitext(sample_name)[0], clip_name)
		out_path = os.path.abspath(os.path.join(audio_dir, f"{stem}{ext}"))
		with open(out_path, "wb") as fh:
			fh.write(raw_bytes)
		written.append(out_path)

	exported_clips.add(clip_name.lower())
	return written


def walk_gameobject(
	go,
	textures_dir,
	audio_dir,
	meshes_by_id,
	raw_mesh_cache,
	materials_by_id,
	tex_cache,
	exported_clips,
	visited,
):
	"""Recursively extract a GameObject hierarchy, its meshes, materials, and audio sources."""
	tr = None
	mesh_pptr = None
	mat_pptrs = []

	for cp in getattr(go, "m_Component", []) or []:
		comp_pptr = cp.component
		if not comp_pptr or not comp_pptr.path_id:
			continue
		comp_type = comp_pptr.type.name
		if comp_type in ("Transform", "RectTransform"):
			tr = comp_pptr.read()
		elif comp_type == "MeshFilter":
			mf = comp_pptr.read()
			if getattr(mf, "m_Mesh", None) and mf.m_Mesh.path_id:
				mesh_pptr = mf.m_Mesh
		elif comp_type == "MeshRenderer":
			mr = comp_pptr.read()
			mat_pptrs = list(getattr(mr, "m_Materials", []) or [])
		elif comp_type == "SkinnedMeshRenderer":
			smr = comp_pptr.read()
			if getattr(smr, "m_Mesh", None) and smr.m_Mesh.path_id:
				mesh_pptr = smr.m_Mesh
			mat_pptrs = list(getattr(smr, "m_Materials", []) or [])
		elif comp_type == "AudioSource":
			try:
				src = comp_pptr.read()
				clip_pptr = getattr(src, "m_audioClip", None)
				if clip_pptr and clip_pptr.path_id:
					save_audio_clip(clip_pptr.read(), audio_dir, exported_clips)
			except Exception:
				pass

	mesh_id = extract_mesh(mesh_pptr, meshes_by_id, raw_mesh_cache) if mesh_pptr else None
	mat_ids = []
	for mp in mat_pptrs:
		mid = extract_material(mp, textures_dir, materials_by_id, tex_cache)
		if mid:
			mat_ids.append(mid)

	node = {
		"name": getattr(go, "m_Name", None) or "GameObject",
		"active": bool(getattr(go, "m_IsActive", True)),
		"local_position": vec3_list(getattr(tr, "m_LocalPosition", None)) if tr else [0.0, 0.0, 0.0],
		"local_rotation": quat_list(getattr(tr, "m_LocalRotation", None)) if tr else [0.0, 0.0, 0.0, 1.0],
		"local_scale": vec3_list(getattr(tr, "m_LocalScale", None), (1.0, 1.0, 1.0)) if tr else [1.0, 1.0, 1.0],
		"mesh_id": mesh_id,
		"material_ids": mat_ids,
		"children": [],
	}

	if tr is not None:
		for child_pptr in getattr(tr, "m_Children", []) or []:
			if not child_pptr or not child_pptr.path_id:
				continue
			ckey = obj_key(child_pptr)
			if ckey in visited:
				continue
			visited.add(ckey)
			try:
				child_tr = child_pptr.read()
				child_go_pptr = getattr(child_tr, "m_GameObject", None)
				if child_go_pptr and child_go_pptr.path_id:
					child_go = child_go_pptr.read()
					node["children"].append(
						walk_gameobject(
							child_go,
							textures_dir,
							audio_dir,
							meshes_by_id,
							raw_mesh_cache,
							materials_by_id,
							tex_cache,
							exported_clips,
							visited,
						)
					)
			except Exception:
				continue

	return node


def is_blueprint_mesh_name(name):
	"""Return True for build-ghost outline meshes (e.g. 'StructureChair_outline') that carry no UVs or textures."""
	return bool(name) and name.lower().endswith("_outline")


def score_prefab_root(go, depth=0):
	"""Score a root GameObject by how many real (non-blueprint) meshes it carries.

	Stationeers ships a separate hologram 'blueprint' root with the same name as the real prefab.
	The blueprint only has an untextured, UV-less '<name>_outline' mesh, so it must lose to the real prefab.
	"""
	if depth > 12:
		return 0
	score = 0
	tr = None
	for cp in getattr(go, "m_Component", []) or []:
		comp_pptr = cp.component
		if not comp_pptr or not comp_pptr.path_id:
			continue
		comp_type = comp_pptr.type.name
		try:
			if comp_type in ("Transform", "RectTransform"):
				tr = comp_pptr.read()
			elif comp_type in ("MeshFilter", "SkinnedMeshRenderer"):
				comp = comp_pptr.read()
				mesh_pptr = getattr(comp, "m_Mesh", None)
				if mesh_pptr and mesh_pptr.path_id:
					mesh_name = getattr(mesh_pptr.read(), "m_Name", None)
					score += 0 if is_blueprint_mesh_name(mesh_name) else 1
		except Exception:
			continue
	if tr is not None:
		for child_pptr in getattr(tr, "m_Children", []) or []:
			try:
				child_go = child_pptr.read().m_GameObject.read()
				score += score_prefab_root(child_go, depth + 1)
			except Exception:
				continue
	return score


def is_root_gameobject(go):
	"""Return True if the GameObject's Transform has no parent."""
	for cp in getattr(go, "m_Component", []) or []:
		if cp.component and cp.component.path_id and cp.component.type.name in ("Transform", "RectTransform"):
			try:
				tr = cp.component.read()
				father = getattr(tr, "m_Father", None)
				return father is None or father.path_id == 0
			except Exception:
				return True
	return True


def dump_prefab(go, out_root, build_blend_script, blender_bin, make_blend):
	"""Dump a single GameObject prefab into Assets/Raw/<PrefabName>/."""
	prefab_name = sanitize_name(getattr(go, "m_Name", None), "Prefab")
	prefab_dir = os.path.join(out_root, prefab_name)
	textures_dir = os.path.join(prefab_dir, "textures")
	audio_dir = os.path.join(prefab_dir, "audio")
	os.makedirs(prefab_dir, exist_ok=True)

	meshes_by_id = {}
	raw_mesh_cache = {}
	materials_by_id = {}
	tex_cache = {}
	exported_clips = set()
	visited = set()

	root_node = walk_gameobject(
		go,
		textures_dir,
		audio_dir,
		meshes_by_id,
		raw_mesh_cache,
		materials_by_id,
		tex_cache,
		exported_clips,
		visited,
	)

	manifest = {
		"prefab": prefab_name,
		"root": root_node,
		"meshes": list(meshes_by_id.values()),
		"materials": list(materials_by_id.values()),
	}

	if make_blend and blender_bin and os.path.isfile(build_blend_script):
		blend_path = os.path.abspath(os.path.join(prefab_dir, f"{prefab_name}.blend"))
		with tempfile.NamedTemporaryFile("w", suffix=".json", delete=False, encoding="utf-8") as tmp:
			json.dump(manifest, tmp)
			tmp_path = tmp.name

		try:
			proc = subprocess.run(
				[
					blender_bin,
					"--background",
					"--factory-startup",
					"--python-exit-code",
					"1",
					"--python",
					build_blend_script,
					"--",
					tmp_path,
					blend_path,
				],
				capture_output=True,
				text=True,
			)
			if proc.returncode != 0:
				print(f"[dump_assets] Blender failed for '{prefab_name}':\n{proc.stderr or proc.stdout}", file=sys.stderr)
				return False
		finally:
			if os.path.exists(tmp_path):
				os.remove(tmp_path)

		print(
			f"  [prefab] {blend_path} "
			f"({len(meshes_by_id)} mesh(es), {len(materials_by_id)} material(s), {len(exported_clips)} clip(s))"
		)
		return True

	# Fallback / --no-blend: write hierarchy.json + raw .obj meshes
	meshes_dir = os.path.join(prefab_dir, "meshes")
	if raw_mesh_cache:
		os.makedirs(meshes_dir, exist_ok=True)
		for key, mesh in raw_mesh_cache.items():
			stem = sanitize_name(getattr(mesh, "m_Name", None), key.replace(":", "_"))
			obj_path = os.path.join(meshes_dir, f"{stem}.obj")
			with open(obj_path, "w", encoding="utf-8") as fh:
				fh.write(mesh.export())

	summary = {
		"prefab": prefab_name,
		"root": root_node,
		"materials": list(materials_by_id.values()),
	}
	hier_path = os.path.join(prefab_dir, "hierarchy.json")
	with open(hier_path, "w", encoding="utf-8") as fh:
		json.dump(summary, fh, indent=2)

	print(f"  [prefab] {prefab_dir} (hierarchy.json + {len(raw_mesh_cache)} .obj mesh(es))")
	return True


def main():
	"""Parse CLI arguments, load Stationeers asset files, and export matching assets."""
	parser = argparse.ArgumentParser(description="Dump Stationeers assets into Assets/Raw/.")
	parser.add_argument("--game-data", required=True, help="Path to Stationeers rocketstation_Data directory")
	parser.add_argument("--out", required=True, help="Output directory (e.g. Assets/Raw)")
	parser.add_argument(
		"--query",
		required=True,
		action="append",
		help="Asset name substring or glob pattern (repeatable; use '[S]tructureX' for an exact name)",
	)
	parser.add_argument(
		"--type",
		dest="asset_type",
		choices=("all", "prefab", "audio", "texture", "mesh"),
		default="all",
		help="Asset type to dump (default: all)",
	)
	parser.add_argument("--blender", default="blender", help="Path to Blender executable")
	parser.add_argument("--no-blend", action="store_true", help="Export hierarchy.json + .obj instead of .blend")
	args = parser.parse_args()

	if not os.path.isdir(args.game_data):
		print(f"Error: Stationeers data directory not found: {args.game_data}", file=sys.stderr)
		return 1

	blender_bin = None
	if not args.no_blend and args.asset_type in ("all", "prefab"):
		blender_bin = shutil.which(args.blender)
		if not blender_bin:
			print(
				f"Error: Blender ('{args.blender}') not found on PATH. Install Blender or pass --no-blend.",
				file=sys.stderr,
			)
			return 1

	build_blend_script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "build_blend.py")

	print(f"Loading Stationeers asset index from {args.game_data}...")
	env = load_game_environment(args.game_data)

	os.makedirs(args.out, exist_ok=True)
	dumped_count = 0

	# 1. Prefabs (GameObjects): prefer root prefabs; fall back to child GameObjects if no root matched
	if args.asset_type in ("all", "prefab"):
		best_roots = {}  # lowercase name -> (score, go); the real prefab beats its same-named blueprint ghost
		child_matches = []
		seen_children = set()

		for obj in env.objects:
			if obj.type.name != "GameObject":
				continue
			try:
				go = obj.read()
			except Exception:
				continue
			name = getattr(go, "m_Name", None)
			if not name_matches(name, args.query):
				continue
			key = name.lower()
			if is_root_gameobject(go):
				score = score_prefab_root(go)
				if key not in best_roots or score > best_roots[key][0]:
					best_roots[key] = (score, go)
			elif key not in seen_children:
				seen_children.add(key)
				child_matches.append(go)

		root_matches = [go for _, go in best_roots.values()]
		for go in (root_matches or child_matches):
			if dump_prefab(go, args.out, build_blend_script, blender_bin, not args.no_blend):
				dumped_count += 1

	# 2. AudioClips
	if args.asset_type in ("all", "audio"):
		audio_dir = os.path.join(args.out, "Audio")
		exported_clips = set()
		for _, clip in iter_matching_objects(env, "AudioClip", args.query):
			for path in save_audio_clip(clip, audio_dir, exported_clips):
				print(f"  [audio] {path}")
				dumped_count += 1

	# 3. Standalone Textures (explicit --type texture, or fallback in --type all when nothing else matched)
	if args.asset_type == "texture" or (args.asset_type == "all" and dumped_count == 0):
		tex_dir = os.path.join(args.out, "Textures")
		for name, tex in iter_matching_objects(env, "Texture2D", args.query):
			os.makedirs(tex_dir, exist_ok=True)
			out_path = os.path.abspath(os.path.join(tex_dir, f"{sanitize_name(name)}.png"))
			try:
				img = tex.image
				if img is not None:
					img.save(out_path)
					print(f"  [texture] {out_path}")
					dumped_count += 1
			except Exception as ex:
				print(f"[dump_assets] Warning: could not export texture '{name}': {ex}", file=sys.stderr)

	# 4. Standalone Meshes (explicit --type mesh, or fallback in --type all when nothing else matched)
	if args.asset_type == "mesh" or (args.asset_type == "all" and dumped_count == 0):
		mesh_dir = os.path.join(args.out, "Meshes")
		for name, mesh in iter_matching_objects(env, "Mesh", args.query):
			os.makedirs(mesh_dir, exist_ok=True)
			out_path = os.path.abspath(os.path.join(mesh_dir, f"{sanitize_name(name)}.obj"))
			try:
				with open(out_path, "w", encoding="utf-8") as fh:
					fh.write(mesh.export())
				print(f"  [mesh] {out_path}")
				dumped_count += 1
			except Exception as ex:
				print(f"[dump_assets] Warning: could not export mesh '{name}': {ex}", file=sys.stderr)

	if dumped_count == 0:
		print(f"No matching '{args.asset_type}' assets found for query '{', '.join(args.query)}'.", file=sys.stderr)
		return 1

	print(f"Done. Exported {dumped_count} asset(s) to {args.out}")
	return 0


if __name__ == "__main__":
	sys.exit(main())
