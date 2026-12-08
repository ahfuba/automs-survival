// Shared by the long view's ground and water (FarTerrain.cs): where real chunks are drawn, the far
// terrain gives way to them, and nothing is drawn outside the world.

// Per chunk column round the viewer: R the lowest chunk layer drawn, G one past the highest.
uniform sampler2D drawn_chunks : filter_nearest;
uniform ivec2 mask_origin;
uniform int mask_size;
uniform float chunk_size;
uniform vec4 world_bounds; // min x, min z, max x, max z (metres)

varying vec3 world_pos;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

// Whether this spot of far terrain is hidden: outside the world, or where a chunk is drawn.
bool cut_away(vec3 p) {
	if (p.x < world_bounds.x || p.z < world_bounds.y || p.x >= world_bounds.z || p.z >= world_bounds.w)
		return true;
	ivec2 column = ivec2(floor(p.xz / chunk_size)) - mask_origin;
	if (any(lessThan(column, ivec2(0))) || any(greaterThanEqual(column, ivec2(mask_size))))
		return false;
	vec2 span = texelFetch(drawn_chunks, column, 0).rg;
	float layer = p.y / chunk_size;
	return layer >= span.r && layer < span.g;
}
