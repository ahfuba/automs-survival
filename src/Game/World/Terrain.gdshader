// Terrain: pixel-art block textures, projected from the world grid so texture pixels line up
// with blocks on both crisp and smooth surfaces, plus material blending along pixel-stepped edges.
shader_type spatial;

// One layer per texture, 16 × 16. Filtered "nearest" for crisp pixels.
uniform sampler2DArray block_textures : source_color, filter_nearest_mipmap_anisotropic, repeat_enable;
// Two rows, one texel per block ID. Row 0: R, G, B = top, side, bottom layer + 1 (0 = no texture),
// A = blend reach. Row 1: fallback color (sRGB); A = random orientation (0 fixed, 1 any, 2 sides
// mirror only), plus 4 for self blending.
uniform sampler2D block_info : filter_nearest;
uniform float texture_size = 16.0;
// How ragged blend edges are (0 = straight), for both self and global blending.
uniform float edge_noise = 0.55;

varying vec3 world_pos;
varying vec3 world_normal;
varying flat vec4 face;    // block ID, overlay ID (−1 none), shade, keep seams (no self blending)
varying flat vec4 corners; // overlay weight at face UV (0,0), (1,0), (1,1), (0,1)

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	world_normal = normalize((MODEL_MATRIX * vec4(NORMAL, 0.0)).xyz);
	face = CUSTOM0;
	corners = CUSTOM1;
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
	return smooth_part * 0.75 + hash(pixel + 17.0) * 0.25;
}

// The one ragged-edge rule both kinds of blending use: how far (in blocks, ±edge_noise/2) the
// edge is pushed at this texture pixel.
float rough(vec2 pixel, float seed) {
	return (pixel_noise(pixel + seed) - 0.5) * edge_noise;
}

// Layer for a block in a projection (0 top, 1 side, 2 bottom), or −1.
float layer_of(float id, int projection) {
	vec4 info = texelFetch(block_info, ivec2(int(id), 0), 0);
	float value = projection == 0 ? info.r : projection == 1 ? info.g : info.b;
	return round(value * 255.0) - 1.0;
}

void fragment() {
	// Project along the axis the surface faces most.
	vec3 n = world_normal;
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

	float layer = layer_of(material, projection);
	vec3 albedo;
	if (layer >= 0.0) {
		// Random orientation per block tile, so natural ground doesn't show a repeating grid.
		int flags = int(round(texelFetch(block_info, ivec2(int(material), 1), 0).a * 255.0));
		int orientation = flags & 3;
		vec2 tile = floor(uv);
		// Self blending: the same ragged pixel edge as global blending, between this block's copy
		// of the texture and its same-material neighbor's, instead of a straight seam.
		if ((flags & 4) != 0 && face.w < 0.5) {
			float seed = float(projection) * 211.0 + (a.x > a.z ? 0.0 : 517.0);
			tile = floor(uv + vec2(rough(pixel, seed), rough(pixel, seed + 1013.0)));
		}
		vec2 local = uv - tile; // may poke past 0–1 into the neighbor; textures repeat
		if (orientation > 0) {
			float pick = hash(tile * 1.37 + float(projection) * 57.0 + (a.x > a.z ? 0.0 : 91.0));
			bool sides_only_mirror = orientation == 2 && projection == 1;
			int turns = sides_only_mirror ? 0 : int(pick * 4.0);
			if (fract(pick * 8.0) >= 0.5)
				local.x = 1.0 - local.x;
			for (int i = 0; i < turns; i++)
				local = vec2(1.0 - local.y, local.x);
		}
		albedo = textureGrad(block_textures, vec3(fract(local), layer), du, dv).rgb;
	} else {
		// No texture yet: the block's fallback color (row 1 of the info texture).
		albedo = srgb_to_linear(texelFetch(block_info, ivec2(int(material), 1), 0).rgb);
	}
	ALBEDO = albedo * face.z;
	ROUGHNESS = 1.0;
}
