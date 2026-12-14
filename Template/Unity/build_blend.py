#!/usr/bin/env python3
# Copyright (c) 2026 Aelita Styles
# SPDX-License-Identifier: MIT
"""Headless Blender script that reconstructs a Unity prefab hierarchy into a .blend file.

Invoked by dump_assets.py as:
    blender --background --factory-startup --python build_blend.py -- <manifest.json> <output.blend>
"""

import json
import os
import sys

import bpy
from mathutils import Quaternion, Vector


def unity_pos_to_blender(pos):
	"""Convert Unity left-handed Y-up position (x, y, z) to Blender right-handed Z-up (x, z, y)."""
	return Vector((pos[0], pos[2], pos[1]))


def unity_scale_to_blender(scale):
	"""Convert Unity local scale (sx, sy, sz) to Blender (sx, sz, sy)."""
	return Vector((scale[0], scale[2], scale[1]))


def unity_rot_to_blender(rot):
	"""Convert Unity quaternion (x, y, z, w) to Blender quaternion (w, -x, -z, -y)."""
	return Quaternion((rot[3], -rot[0], -rot[2], -rot[1]))


def load_image(abs_path, colorspace="sRGB"):
	"""Load an image file into Blender with the requested colour space."""
	if not abs_path or not os.path.isfile(abs_path):
		return None
	img = bpy.data.images.load(abs_path, check_existing=True)
	try:
		img.colorspace_settings.name = colorspace
	except Exception:
		pass
	return img


def build_material(mat_info, cache):
	"""Create or reuse a Principled BSDF material matching the dumped Unity material."""
	key = mat_info["id"]
	if key in cache:
		return cache[key]

	mat = bpy.data.materials.new(name=mat_info["name"])
	if hasattr(mat, "use_nodes") and not mat.use_nodes:
		mat.use_nodes = True

	tree = mat.node_tree
	nodes = tree.nodes
	links = tree.links

	bsdf = next((n for n in nodes if n.type == "BSDF_PRINCIPLED"), None)
	if bsdf is None:
		bsdf = nodes.new("ShaderNodeBsdfPrincipled")

	# Base colour
	color = mat_info.get("color")
	if color and len(color) >= 3:
		bsdf.inputs["Base Color"].default_value = (
			color[0],
			color[1],
			color[2],
			color[3] if len(color) >= 4 else 1.0,
		)

	metallic = mat_info.get("metallic")
	if metallic is not None and "Metallic" in bsdf.inputs:
		bsdf.inputs["Metallic"].default_value = float(metallic)

	smoothness = mat_info.get("smoothness")
	if smoothness is not None and "Roughness" in bsdf.inputs:
		bsdf.inputs["Roughness"].default_value = max(0.0, min(1.0, 1.0 - float(smoothness)))

	textures = mat_info.get("textures", {})

	# Albedo texture (_MainTex)
	albedo_path = textures.get("_MainTex")
	if albedo_path:
		img = load_image(albedo_path, "sRGB")
		if img is not None:
			tex_node = nodes.new("ShaderNodeTexImage")
			tex_node.image = img
			tex_node.location = (-400, 300)
			links.new(tex_node.outputs["Color"], bsdf.inputs["Base Color"])

	# Normal map (_BumpMap)
	bump_path = textures.get("_BumpMap")
	if bump_path and "Normal" in bsdf.inputs:
		img = load_image(bump_path, "Non-Color")
		if img is not None:
			tex_node = nodes.new("ShaderNodeTexImage")
			tex_node.image = img
			tex_node.location = (-600, -250)
			normal_node = nodes.new("ShaderNodeNormalMap")
			normal_node.location = (-300, -250)
			links.new(tex_node.outputs["Color"], normal_node.inputs["Color"])
			links.new(normal_node.outputs["Normal"], bsdf.inputs["Normal"])

	# Emission (_EmissionMap / _EmissionColor)
	emission_path = textures.get("_EmissionMap")
	emission_color = mat_info.get("emission_color")
	if emission_path:
		img = load_image(emission_path, "sRGB")
		if img is not None:
			tex_node = nodes.new("ShaderNodeTexImage")
			tex_node.image = img
			tex_node.location = (-400, 0)
			links.new(tex_node.outputs["Color"], bsdf.inputs["Emission Color"])
			bsdf.inputs["Emission Strength"].default_value = 1.0
	elif emission_color and len(emission_color) >= 3 and any(c > 0.001 for c in emission_color[:3]):
		bsdf.inputs["Emission Color"].default_value = (
			emission_color[0],
			emission_color[1],
			emission_color[2],
			1.0,
		)
		bsdf.inputs["Emission Strength"].default_value = 1.0

	cache[key] = mat
	return mat


def build_mesh(mesh_info, mat_infos, mesh_cache, mat_cache):
	"""Create or reuse a Blender Mesh datablock from extracted Unity mesh data."""
	cache_key = (mesh_info["id"], tuple(m["id"] for m in mat_infos))
	if cache_key in mesh_cache:
		return mesh_cache[cache_key]

	verts = [unity_pos_to_blender(v) for v in mesh_info["vertices"]]
	submeshes = mesh_info["submeshes"]

	faces = []
	face_mat_indices = []
	for sub_idx, tris in enumerate(submeshes):
		for tri in tris:
			if len(tri) != 3:
				continue
			a, b, c = tri[0], tri[1], tri[2]
			if a == b or b == c or a == c:
				continue
			# Flip winding to compensate for LH->RH basis reflection (det = -1)
			faces.append((a, c, b))
			face_mat_indices.append(sub_idx)

	mesh = bpy.data.meshes.new(name=mesh_info["name"])
	mesh.from_pydata(verts, [], faces)

	# Assign material slots and per-face material indices
	for mat_info in mat_infos:
		mesh.materials.append(build_material(mat_info, mat_cache))

	if mesh.materials and len(face_mat_indices) == len(mesh.polygons):
		max_idx = len(mesh.materials) - 1
		clamped = [min(idx, max_idx) for idx in face_mat_indices]
		mesh.polygons.foreach_set("material_index", clamped)

	# Assign UV0
	uv0 = mesh_info.get("uv0") or []
	if uv0 and len(uv0) == len(verts):
		uv_layer = mesh.uv_layers.new(name="UVMap")
		loop_uvs = []
		for poly in mesh.polygons:
			for loop_idx in poly.loop_indices:
				v_idx = mesh.loops[loop_idx].vertex_index
				u, v = uv0[v_idx]
				loop_uvs.extend((u, v))
		uv_layer.data.foreach_set("uv", loop_uvs)

	# Enable smooth shading and apply Unity vertex normals where available
	if len(mesh.polygons) > 0:
		mesh.polygons.foreach_set("use_smooth", [True] * len(mesh.polygons))

	normals = mesh_info.get("normals") or []
	if normals and len(normals) == len(verts):
		bl_normals = [unity_pos_to_blender(n).normalized() for n in normals]
		try:
			mesh.normals_split_custom_set_from_vertices(bl_normals)
		except Exception:
			pass

	mesh.update()
	mesh_cache[cache_key] = mesh
	return mesh


def build_node(node, parent_obj, collection, meshes_by_id, materials_by_id, mesh_cache, mat_cache):
	"""Recursively build a Blender object and its children from the prefab hierarchy."""
	mesh_id = node.get("mesh_id")
	mat_ids = node.get("material_ids") or []
	mat_infos = [materials_by_id[mid] for mid in mat_ids if mid in materials_by_id]

	if mesh_id and mesh_id in meshes_by_id:
		mesh_data = build_mesh(meshes_by_id[mesh_id], mat_infos, mesh_cache, mat_cache)
		obj = bpy.data.objects.new(node["name"], mesh_data)
	else:
		obj = bpy.data.objects.new(node["name"], None)
		obj.empty_display_type = "PLAIN_AXES"
		obj.empty_display_size = 0.05

	collection.objects.link(obj)
	if parent_obj is not None:
		obj.parent = parent_obj

	obj.location = unity_pos_to_blender(node["local_position"])
	obj.rotation_mode = "QUATERNION"
	obj.rotation_quaternion = unity_rot_to_blender(node["local_rotation"])
	obj.scale = unity_scale_to_blender(node["local_scale"])

	if not node.get("active", True):
		obj.hide_viewport = True
		obj.hide_render = True

	for child in node.get("children") or []:
		build_node(child, obj, collection, meshes_by_id, materials_by_id, mesh_cache, mat_cache)

	return obj


def cleanup_meshes():
	"""Clean up each unique imported mesh using Merge By Distance (Sharp Edges) and Limited Dissolve (UVs)."""
	view_layer = bpy.context.view_layer
	processed = set()

	for obj in bpy.data.objects:
		if obj.type != "MESH" or obj.data is None or obj.data.as_pointer() in processed:
			continue
		processed.add(obj.data.as_pointer())

		was_hidden_viewport = obj.hide_viewport
		was_hidden = obj.hide_get()
		try:
			obj.hide_viewport = False
			obj.hide_set(False)
			bpy.ops.object.select_all(action="DESELECT")
			obj.select_set(True)
			view_layer.objects.active = obj

			bpy.ops.object.mode_set(mode="EDIT")
			bpy.ops.mesh.select_all(action="SELECT")
			bpy.ops.mesh.remove_doubles(use_sharp_edge_from_normals=True)
			bpy.ops.mesh.dissolve_limited(delimit={"UV"})
			bpy.ops.object.mode_set(mode="OBJECT")
		finally:
			if bpy.context.mode != "OBJECT":
				bpy.ops.object.mode_set(mode="OBJECT")
			obj.hide_set(was_hidden)
			obj.hide_viewport = was_hidden_viewport

	bpy.ops.object.select_all(action="DESELECT")
	view_layer.objects.active = None


def main():
	"""Parse CLI arguments, reconstruct the prefab scene, clean meshes, and save the .blend file."""
	if "--" not in sys.argv:
		raise SystemExit("Usage: blender --background --python build_blend.py -- <manifest.json> <output.blend>")

	args = sys.argv[sys.argv.index("--") + 1 :]
	if len(args) < 2:
		raise SystemExit("Expected <manifest.json> and <output.blend> arguments.")

	manifest_path = os.path.abspath(args[0])
	output_blend = os.path.abspath(args[1])

	with open(manifest_path, "r", encoding="utf-8") as fh:
		manifest = json.load(fh)

	# Clear default startup scene objects
	bpy.ops.wm.read_factory_settings(use_empty=True)

	scene = bpy.context.scene
	collection = scene.collection
	scene.unit_settings.system = "METRIC"
	scene.unit_settings.scale_length = 1.0

	meshes_by_id = {m["id"]: m for m in manifest.get("meshes", [])}
	materials_by_id = {m["id"]: m for m in manifest.get("materials", [])}
	mesh_cache = {}
	mat_cache = {}

	build_node(
		manifest["root"],
		None,
		collection,
		meshes_by_id,
		materials_by_id,
		mesh_cache,
		mat_cache,
	)

	cleanup_meshes()

	os.makedirs(os.path.dirname(output_blend), exist_ok=True)

	# Make image paths relative to the saved .blend file where possible
	try:
		bpy.ops.file.make_paths_relative()
	except Exception:
		pass

	bpy.ops.wm.save_as_mainfile(filepath=output_blend)
	print(f"[build_blend] Saved {output_blend}")


if __name__ == "__main__":
	main()
