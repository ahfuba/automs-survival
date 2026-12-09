// How the near world hands over to the long view (FarFade.cs): a soft band, not a line. Within
// it, each pixel shows the blocks or the far terrain by a fixed dither pattern, the far terrain's
// share growing with distance, so the blocks thin out and dissolve into it. Shared by the chunk
// terrain, the near water and the far terrain (which use the same pattern the other way round,
// so every pixel shows exactly one of the two).

// Where the viewer is (metres).
global uniform vec3 far_viewer;
// x to y: blocks give way to the far terrain. z to w: far trees give way to the forest canopy.
global uniform vec4 far_band;

// Interleaved gradient noise: an even, fine-grained threshold per screen pixel (0–1).
float far_dither(vec2 pixel) {
	return fract(52.9829189 * fract(dot(pixel, vec2(0.06711056, 0.00583715))));
}

float far_distance(vec3 p) {
	return distance(p.xz, far_viewer.xz);
}

// The far terrain's share at a point: 0 inside the band, 1 past it.
float far_blend(vec3 p) {
	return smoothstep(far_band.x, far_band.y, far_distance(p));
}

// How far the ground has curved away under the horizon at a point (metres): a planet's
// curvature (6371 km), as seen from the viewer. A few metres at 10 km, 30 m at 20 km, so far land
// sinks a little below eye height and the horizon is a line where the ground turns away, not
// where the drawn world ends. Drawing only: the world itself is flat.
float far_drop(vec3 p) {
	vec2 d = p.xz - far_viewer.xz;
	return dot(d, d) / (2.0 * 6371000.0);
}

// The canopy's share over far trees: 0 near, 1 where the trees are gone.
float far_canopy(vec3 p) {
	return smoothstep(far_band.z, far_band.w, far_distance(p));
}
