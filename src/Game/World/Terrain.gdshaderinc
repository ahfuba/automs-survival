// The terrain shader's body, shared by Terrain.gdshader (opaque) and TerrainCutout.gdshader
// (see-through leaves, with CUTOUT defined).

// One layer per texture, 16 × 16. Filtered "nearest" for crisp pixels.
uniform sampler2DArray block_textures : source_color, filter_nearest_mipmap_anisotropic, repeat_enable;
// Three rows, one texel per block ID. Row 0: R, G, B = top, side, bottom layer + 1 (0 = no texture).
// Row 1: fallback color (sRGB); A = random orientation (0 fixed, 1 any, 2 sides
// mirror only). Row 2: R = front layer + 1; G, B, A = light the block gives off (0–1 per channel).
uniform sampler2D block_info : filter_nearest;
// Textures are laid over the world one per metre (16 pixels per metre), lined up with the blocks.
// A branch (thinner than its block, in its middle) shows the middle of its texture: a twig's end
// shows the heart of the log rings.
// For terrain pieces that move (a falling tree): texture from the mesh's own vertices plus where
// it was cut from the world, so textures ride along with the piece instead of sliding over it.
uniform bool object_space = false;
uniform vec3 grid_offset = vec3(0.0);

varying vec3 world_pos;

// Block light (see ChunkLight): one layer per chunk, its cells and one beyond, 18 × (18·18)
// texels with rows y + 18·z; channels sky, red, green, blue. Which layer a chunk has comes from
// light_slots, a 32³ map indexed by chunk position (wrapping): layer + 1 in R + 256·G, 0 for none.
// Chunks without one (far off, all open sky) and everything not a chunk (chunk_lit off: bodies,
// far trees) are in full daylight.
uniform sampler2DArray light_volumes : filter_linear, repeat_disable;
uniform highp sampler3D light_slots : filter_nearest, repeat_enable;
uniform bool chunk_lit = false;
uniform float chunk_size = 16.0;
varying vec3 chunk_local;
varying flat float light_slot;

// The world's chunks (not bodies, drops or icons): they dissolve into the long view over a band.
#include "res://src/Game/World/FarFade.gdshaderinc"
uniform bool fade_out = false;
varying flat vec4 face;    // block ID, unused, shade, facing (0 +X, 1 −X, 2 +Y, 3 −Y, 4 +Z, 5 −Z)
varying flat vec2 tex_info; // which of the block's textures (0 top, 1 side, 2 bottom, 3 front), and its quarter turns

void vertex() {
	world_pos = object_space ? VERTEX + grid_offset : (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	chunk_local = VERTEX;
	light_slot = -1.0;
	if (chunk_lit) {
		ivec3 chunk = ivec3(floor(MODEL_MATRIX[3].xyz / chunk_size + 0.5));
		vec3 v = texelFetch(light_slots, ((chunk % 32) + 32) % 32, 0).rgb;
		ivec3 wrap = chunk >> 5;
		int check = (((wrap.x * 3 + wrap.y * 5 + wrap.z * 7) % 256) + 256) % 256;
		if (int(round(v.b * 255.0)) == check)
			light_slot = round(v.r * 255.0) + round(v.g * 255.0) * 256.0 - 1.0;
	}
	face = CUSTOM0;
	tex_info = CUSTOM1.xy;
}

vec3 srgb_to_linear(vec3 c) {
	return mix(pow((c + 0.055) / 1.055, vec3(2.4)), c / 12.92, lessThan(c, vec3(0.04045)));
}

float hash(vec2 p) {
	p = mod(p, 4096.0);
	return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453);
}

// Layer for one of a block's textures (0 top, 1 side, 2 bottom, 3 front), or −1.
float layer_of(float id, int slot) {
	if (slot == 3)
		return round(texelFetch(block_info, ivec2(int(id), 2), 0).r * 255.0) - 1.0;
	vec4 info = texelFetch(block_info, ivec2(int(id), 0), 0);
	float value = slot == 0 ? info.r : slot == 1 ? info.g : info.b;
	return round(value * 255.0) - 1.0;
}

// Light at a point in the chunk (metres from its corner), blended between cell centres: smooth
// light across merged faces, and darker inside corners, where the solid cells (0) pull it down.
vec4 chunk_light(vec3 p) {
	const float B = 18.0;
	vec3 c = clamp(p + 1.0, vec3(0.5), vec3(B - 0.5));
	float zf = c.z - 0.5;
	float z0 = floor(zf);
	float z1 = min(z0 + 1.0, B - 1.0);
	float layer = light_slot;
	vec4 a = texture(light_volumes, vec3(c.x / B, (z0 * B + c.y) / (B * B), layer));
	vec4 b = texture(light_volumes, vec3(c.x / B, (z1 * B + c.y) / (B * B), layer));
	return mix(a, b, zf - z0);
}

// Light level (0–1) to brightness: each level down is 80% of the one above, so light fades
// gently near its source and is soon gone. 0 is black.
vec3 brightness(vec3 level) {
	vec3 b = exp2(-4.8 * (1.0 - level)); // 0.8^(15 steps)
	return max(b - 0.035, 0.0) / 0.965;
}

void fragment() {
	if (fade_out && far_dither(FRAGCOORD.xy) < far_blend(world_pos))
		discard;
	// Project along the axis the face points (from the mesher).
	// Facing codes 8 and up mark see-through faces (in their own surface); the axis is the same.
	int facing = int(round(face.w)) % 8;
	vec3 n = facing == 0 ? vec3(1, 0, 0) : facing == 1 ? vec3(-1, 0, 0) : facing == 2 ? vec3(0, 1, 0)
		: facing == 3 ? vec3(0, -1, 0) : facing == 4 ? vec3(0, 0, 1) : vec3(0, 0, -1);
	vec3 a = abs(n);
	int projection;
	vec2 uv;
	vec2 du;
	vec2 dv;
	vec3 dx = dFdx(world_pos);
	vec3 dy = dFdy(world_pos);
	vec3 p = world_pos;
	if (a.y >= a.x && a.y >= a.z) {
		projection = n.y > 0.0 ? 0 : 2;
		uv = p.xz;
		du = dx.xz;
		dv = dy.xz;
	} else if (a.x >= a.z) {
		projection = 1;
		float s = n.x > 0.0 ? -1.0 : 1.0;
		uv = vec2(p.z * s, -p.y);
		du = vec2(dx.z * s, -dx.y);
		dv = vec2(dy.z * s, -dy.y);
	} else {
		projection = 1;
		float s = n.z > 0.0 ? 1.0 : -1.0;
		uv = vec2(p.x * s, -p.y);
		du = vec2(dx.x * s, -dx.y);
		dv = vec2(dy.x * s, -dy.y);
	}
	// The block's texture as the mesher chose it (a lying log shows bark on top, turned to run along it).
	float material = face.x;
	int slot = int(round(tex_info.x));
	float layer = layer_of(material, slot);
	vec3 albedo;
	float alpha = 1.0;
	if (layer >= 0.0) {
		// Random orientation per 1 m tile (per block), so natural ground doesn't show a repeating grid.
		int orientation = int(round(texelFetch(block_info, ivec2(int(material), 1), 0).a * 255.0));
		vec2 tile = floor(uv);
		vec2 local = uv - tile;
		// The block's rotation first, so the random flips below happen in the texture's own frame.
		int turned = int(round(tex_info.y));
		for (int i = 0; i < turned; i++)
			local = vec2(1.0 - local.y, local.x);
		if (orientation > 0) {
			float pick = hash(tile * 1.37 + float(projection) * 57.0 + (a.x > a.z ? 0.0 : 91.0));
			bool sides_only_mirror = orientation == 2 && slot == 1;
			int turns = sides_only_mirror ? 0 : int(pick * 4.0);
			if (fract(pick * 8.0) >= 0.5)
				local.x = 1.0 - local.x;
			for (int i = 0; i < turns; i++)
				local = vec2(1.0 - local.y, local.x);
		}
		vec4 texel = textureGrad(block_textures, vec3(local, layer), du, dv);
		albedo = texel.rgb;
		alpha = texel.a;
	} else {
		// No texture yet: the block's fallback color (row 1 of the info texture).
		albedo = srgb_to_linear(texelFetch(block_info, ivec2(int(material), 1), 0).rgb);
	}
	// Per-block brightness only for untextured blocks; textures bring their own variety.
	ALBEDO = layer >= 0.0 ? albedo : albedo * face.z;
#ifdef CUTOUT
	// Leaves: fully transparent texture pixels are holes. Untextured blocks stay solid.
	ALPHA = layer >= 0.0 ? alpha : 1.0;
	ALPHA_SCISSOR_THRESHOLD = 0.5;
#endif
	ROUGHNESS = 1.0;

	// Sky light dims the sun and the sky's light together (dark caves, shade under overhangs);
	// lamps and lava add their colour on top.
	if (light_slot >= 0.0) {
		vec4 light = chunk_light(chunk_local + n * 0.5);
		float sky = brightness(vec3(light.r)).r;
		AO = sky;
		AO_LIGHT_AFFECT = 1.0;
		EMISSION = ALBEDO * (brightness(light.gba) * 1.4 + 0.012);
	}
	// Lamps glow in their own light, bright enough to bloom.
	vec3 glow = texelFetch(block_info, ivec2(int(material), 2), 0).gba;
	EMISSION += ALBEDO * glow * 2.5;
}
