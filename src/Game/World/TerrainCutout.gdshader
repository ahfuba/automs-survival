// Terrain for see-through blocks (leaves): the same as Terrain.gdshader, but fully transparent
// texture pixels are cut out.
shader_type spatial;

#define CUTOUT
#include "res://src/Game/World/Terrain.gdshaderinc"
