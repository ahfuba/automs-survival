// The long view's ground (and, with `trees`, its trees in blocks), textured with the same block textures as the near terrain (one per
// metre, lined up with the blocks), so where the two meet they look alike; further off the
// textures' smallest mipmaps blend them to their average colour. Forests: the real trees in
// blocks out to about 2 km, then a canopy (lifted to the treetops) takes over.
shader_type spatial;
render_mode cull_back;

#include "res://src/Game/World/FarTerrain.gdshaderinc"

uniform sampler2DArray block_textures : source_color, filter_nearest_mipmap_anisotropic, repeat_enable;
uniform sampler2D block_info : filter_nearest;
uniform vec3 oak_leaves : source_color;
uniform vec3 pine_leaves : source_color;
// Drawing the far trees (FarTerrain.BuildTrees): they thin out into the canopy far off.
uniform bool trees = false;

varying vec3 world_pos;
varying vec3 world_normal;
varying flat float block; // per triangle: blocks don't blend
varying float forest;
varying float pines;
// The block's colour at each corner, blended smoothly across the triangle: far off, where single
// blocks are too small to see, the ground shades from one corner's block to the next instead of
// showing each triangle in one block (snow, rock and grass in triangular patches on far ranges).
varying vec3 corner_colour;

vec3 srgb_to_linear(vec3 c) {
	return mix(pow((c + 0.055) / 1.055, vec3(2.4)), c / 12.92, lessThan(c, vec3(0.04045)));
}

void vertex() {
	vec3 p = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	// The forest canopy rises as the far trees fade, so forests keep their height on the horizon.
	VERTEX.y += CUSTOM0.w * far_canopy(p);
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	VERTEX.y -= far_drop(world_pos); // drawn curving away; world_pos stays where it is in the world
	world_normal = (MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz;
	block = CUSTOM0.x;
	forest = CUSTOM0.y;
	pines = CUSTOM0.z;
	corner_colour = srgb_to_linear(texelFetch(block_info, ivec2(int(CUSTOM0.x), 1), 0).rgb);
}


// A block's texture (0 top, 1 side) at a spot, or its fallback colour.
vec3 block_colour(float id, int slot, vec2 uv) {
	vec4 info = texelFetch(block_info, ivec2(int(id), 0), 0);
	float layer = round((slot == 0 ? info.r : info.g) * 255.0) - 1.0;
	vec3 fallback = srgb_to_linear(texelFetch(block_info, ivec2(int(id), 1), 0).rgb);
	if (layer < 0.0)
		return fallback;
	// Leaves' see-through pixels: the shade inside the crown.
	vec4 texel = texture(block_textures, vec3(uv, layer));
	return mix(fallback * 0.5, texel.rgb, texel.a);
}

void fragment() {
	vec3 n = normalize(world_normal);
	// Faces lie on block (and so chunk) boundaries: which chunk a face belongs to is the one its
	// block is in, just behind it. Testing the face itself would ask the empty chunk beside a
	// treetop or a chunk's top layer, keep the far face, and it would fight the real one.
	vec3 inside = world_pos - n * 0.05;
	if (cut_away(inside, FRAGCOORD.xy) || (trees && far_dither(FRAGCOORD.xy) < far_canopy(world_pos)))
		discard;
	vec3 p = world_pos;
	// Tops on level ground, the block's side texture on steep slopes (as a cliff of blocks shows).
	vec3 top = block_colour(block, 0, p.xz);
	vec3 side = block_colour(block, 1, abs(n.x) > abs(n.z) ? vec2(p.z, -p.y) : vec2(p.x, -p.y));
	vec3 ground = mix(side, top, smoothstep(0.55, 0.8, n.y));
	ground = mix(ground, corner_colour, trees ? 0.0 : smoothstep(250.0, 700.0, far_distance(p)));
	vec3 canopy = mix(oak_leaves, pine_leaves, pines) * 0.7; // crowns in their own shade
	// Under the far trees the floor is grass; past them, the canopy covers it.
	float cover = forest * far_canopy(p);
	ALBEDO = mix(ground, canopy, cover);
	ROUGHNESS = 1.0;
	SPECULAR = 0.2;
}
