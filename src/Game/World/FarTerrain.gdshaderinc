// Shared by the long view's ground, water and trees (FarTerrain.cs): where real chunks are drawn,
// the far terrain gives way to them (softly, see FarFade.gdshaderinc), and nothing is drawn
// outside the world.

#include "res://src/Game/World/FarFade.gdshaderinc"

// Per chunk column round the viewer: R the lowest chunk layer drawn, G one past the highest.
uniform sampler2D drawn_chunks : filter_nearest;
uniform ivec2 mask_origin;
uniform int mask_size;
uniform float chunk_size;
uniform vec4 world_bounds; // min x, min z, max x, max z (metres)

// Whether the far terrain at a point gives way here (this pixel): outside the world, or where a
// chunk is drawn, by the hand-over's share there.
bool cut_away(vec3 p, vec2 pixel) {
	if (p.x < world_bounds.x || p.z < world_bounds.y || p.x >= world_bounds.z || p.z >= world_bounds.w)
		return true;
	ivec2 column = ivec2(floor(p.xz / chunk_size)) - mask_origin;
	if (any(lessThan(column, ivec2(0))) || any(greaterThanEqual(column, ivec2(mask_size))))
		return false;
	vec2 span = texelFetch(drawn_chunks, column, 0).rg;
	float layer = p.y / chunk_size;
	if (layer < span.r || layer >= span.g)
		return false;
	// The chunk is drawn here: the far terrain only takes the pixels the blocks leave.
	return far_dither(pixel) >= far_blend(p);
}
