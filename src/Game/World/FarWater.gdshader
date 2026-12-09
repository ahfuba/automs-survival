// The long view's water: the sea, lakes and rivers as one opaque surface (from afar there is no
// seeing into it), darker where it is deep (COLOR.a: depth, 0 at the shore to 1 at 12 m), with the
// sky's glint.
shader_type spatial;
render_mode cull_back, specular_schlick_ggx;

#include "res://src/Game/World/FarTerrain.gdshaderinc"

varying vec3 world_pos;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	VERTEX.y -= far_drop(world_pos);
}

void fragment() {
	if (cut_away(world_pos, FRAGCOORD.xy))
		discard;
	vec3 water = vec3(0.018, 0.12, 0.40); // the near water's colour where it is deep
	vec3 shallow = vec3(0.10, 0.25, 0.30);
	ALBEDO = mix(shallow, water, smoothstep(0.0, 1.0, COLOR.a));
	ROUGHNESS = 0.12;
	SPECULAR = 0.45;
}
