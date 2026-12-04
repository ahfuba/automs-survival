// The terrain shader's body, shared by Terrain.gdshader (opaque) and TerrainCutout.gdshader
// (see-through leaves, with CUTOUT defined).

// One layer per texture, 16 × 16. Filtered "nearest" for crisp pixels.
uniform sampler2DArray block_textures : source_color, filter_nearest_mipmap_anisotropic, repeat_enable;
// Three rows, one texel per block ID. Row 0: R, G, B = top, side, bottom layer + 1 (0 = no texture),
// A = blend reach. Row 1: fallback color (sRGB); A = random orientation (0 fixed, 1 any, 2 sides
// mirror only). Row 2: R = front layer + 1.
uniform sampler2D block_info : filter_nearest;
uniform float texture_size = 16.0;
// How ragged blend edges are (0 = straight).
uniform float edge_noise = 0.55;
// For terrain pieces that move (a falling tree): texture from the mesh's own vertices plus where
// it was cut from the world, so textures ride along with the piece instead of sliding over it.
uniform bool object_space = false;
uniform vec3 grid_offset = vec3(0.0);

varying vec3 world_pos;
varying flat vec4 face;    // block ID, overlay ID (−1 none), shade, facing (0 +X, 1 −X, 2 +Y, 3 −Y, 4 +Z, 5 −Z)
varying flat vec4 corners; // overlay weight at face UV (0,0), (1,0), (1,1), (0,1)
varying flat vec2 tex_info; // which of the block's textures (0 top, 1 side, 2 bottom, 3 front), and its quarter turns

void vertex() {
	world_pos = object_space ? VERTEX + grid_offset : (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	face = CUSTOM0;
	corners = CUSTOM1;
	tex_info = CUSTOM2.xy;
}

vec3 srgb_to_linear(vec3 c) {
	return mix(pow((c + 0.055) / 1.055, vec3(2.4)), c / 12.92, lessThan(c, vec3(0.04045)));
}

float hash(vec2 p) {
	p = mod(p, 4096.0);
	return fract(sin(dot(p, vec2(127.1, 311.7))) * 43758.5453);
}

// Blobby noise sampled at whole texture pixels, so edges step pixel by pixel.
float pixel_noise(vec2 pixel) {
	vec2 p = pixel / 3.0;
	vec2 i = floor(p);
	vec2 f = fract(p);
	f = f * f * (3.0 - 2.0 * f);
	float smooth_part = mix(mix(hash(i), hash(i + vec2(1.0, 0.0)), f.x),
		mix(hash(i + vec2(0.0, 1.0)), hash(i + vec2(1.0, 1.0)), f.x), f.y);
	return smooth_part;
}

// How far (in blocks, ±edge_noise/2) a global blend edge is pushed at this texture pixel.
float rough(vec2 pixel, float seed) {
	return (pixel_noise(pixel + seed) - 0.5) * edge_noise;
}

// Layer for one of a block's textures (0 top, 1 side, 2 bottom, 3 front), or −1.
float layer_of(float id, int slot) {
	if (slot == 3)
		return round(texelFetch(block_info, ivec2(int(id), 2), 0).r * 255.0) - 1.0;
	vec4 info = texelFetch(block_info, ivec2(int(id), 0), 0);
	float value = slot == 0 ? info.r : slot == 1 ? info.g : info.b;
	return round(value * 255.0) - 1.0;
}

void fragment() {
	// Project along the axis the whole face points most (from the mesher), so a face never
	// splits between projections the way smoothed lighting normals would make it.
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
	if (a.y >= a.x && a.y >= a.z) {
		projection = n.y > 0.0 ? 0 : 2;
		uv = world_pos.xz;
		du = dx.xz;
		dv = dy.xz;
	} else if (a.x >= a.z) {
		projection = 1;
		float s = n.x > 0.0 ? -1.0 : 1.0;
		uv = vec2(world_pos.z * s, -world_pos.y);
		du = vec2(dx.z * s, -dx.y);
		dv = vec2(dy.z * s, -dy.y);
	} else {
		projection = 1;
		float s = n.z > 0.0 ? 1.0 : -1.0;
		uv = vec2(world_pos.x * s, -world_pos.y);
		du = vec2(dx.x * s, -dx.y);
		dv = vec2(dy.x * s, -dy.y);
	}
	vec2 pixel = floor(uv * texture_size);

	// Blending: show the overlay material where its weight, roughened per pixel, passes the reach.
	float material = face.x;
	if (face.y >= 0.0) {
		vec2 q = (floor(UV * texture_size) + 0.5) / texture_size;
		float w = mix(mix(corners.x, corners.y, q.x), mix(corners.w, corners.z, q.x), q.y);
		float reach = texelFetch(block_info, ivec2(int(face.y), 0), 0).a;
		float axis_seed = float(projection) * 911.0 + (a.x > a.z ? 0.0 : 433.0);
		if (w > 0.02 && w + rough(pixel, axis_seed) > 1.0 - reach)
			material = face.y;
	}

	// The block's own texture as the mesher chose it (a lying log shows bark on top, turned to run
	// along it); a blended-over material just follows the projection.
	bool own = material == face.x;
	int slot = own ? int(round(tex_info.x)) : projection;
	float layer = layer_of(material, slot);
	vec3 albedo;
	float alpha = 1.0;
	if (layer >= 0.0) {
		// Random orientation per block tile, so natural ground doesn't show a repeating grid.
		int orientation = int(round(texelFetch(block_info, ivec2(int(material), 1), 0).a * 255.0));
		vec2 tile = floor(uv);
		vec2 local = uv - tile;
		// The block's rotation first, so the random flips below happen in the texture's own frame.
		int turned = own ? int(round(tex_info.y)) : 0;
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
}
