// The long view's ground: the colour of the top block (averaged from its texture) under any
// forest canopy, lit like the near terrain. No shadows of its own; the haze is the environment's.
shader_type spatial;
render_mode cull_back;

#include "res://src/Game/World/FarTerrain.gdshaderinc"

void fragment() {
	if (cut_away(world_pos))
		discard;
	// A little darker than the faces' average: up close, side faces and the grooves between blocks shade it.
	ALBEDO = COLOR.rgb * 0.85;
	ROUGHNESS = 1.0;
	SPECULAR = 0.2;
}
