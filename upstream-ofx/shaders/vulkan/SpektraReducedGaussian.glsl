// Coarse centers share the full image's origin across every tile. This
// makes the tent weights and reconstruction phase independent of tiling.
uvec2 reducedExtent(uint factor) {
  const uvec2 phase = uvec2(params.tileOriginX, params.tileOriginY) % factor;
  return (phase + uvec2(params.width, params.height) + factor - 1u) / factor;
}

vec4 sampleReduced(ivec2 position, uvec2 extent) {
  return loadSourcePixel(safeIndex(position.y, extent.y) * extent.x + safeIndex(position.x, extent.x));
}

vec4 reduceTent(uvec2 cell, uvec2 extent, uint factor, bool horizontal) {
  const uint axisCell = horizontal ? cell.x : cell.y;
  const uint tileOrigin = horizontal ? params.tileOriginX : params.tileOriginY;
  const float center = float(axisCell * factor) - float(tileOrigin % factor) + .5 * float(factor - 1u);
  const int origin = int(floor(center));
  const int scale = int(factor);
  vec4 result = vec4(0.0);
  for (int offset = 1 - scale; offset <= scale; ++offset) {
    const int coordinate = origin + offset;
    const float weight = max(0.0, 1.0 - abs(float(coordinate) - center) / float(factor));
    const vec4 pixel = horizontal ? sampleSource(coordinate, int(cell.y))
      : loadSourcePixel(safeIndex(coordinate, params.height) * extent.x + cell.x);
    result += weight * pixel;
  }
  return result / float(factor);
}

vec4 blurReduced(uvec2 cell, uvec2 extent, uint factor, ivec2 direction, float fullSigma) {
  const float sigma = fullSigma / float(factor);
  const int radius = min(int(ceil(3.0 * sigma)), 256);
  vec4 result = vec4(0.0);
  float weightSum = 0.0;
  for (int offset = -radius; offset <= radius; ++offset) {
    const float weight = gaussianWeight(float(offset), sigma);
    result += weight * sampleReduced(ivec2(cell) + offset * direction, extent);
    weightSum += weight;
  }
  return result / max(weightSum, 1.0e-8);
}

vec4 reconstructReduced(uvec2 pixel, uint factor) {
  const uvec2 extent = reducedExtent(factor);
  const uvec2 phase = uvec2(params.tileOriginX, params.tileOriginY) % factor;
  const vec2 point = (vec2(pixel + phase) - .5 * float(factor - 1u)) / float(factor);
  const ivec2 lower = ivec2(floor(point));
  const vec2 fraction = fract(point);
  const vec4 top = mix(sampleReduced(lower, extent), sampleReduced(lower + ivec2(1, 0), extent), fraction.x);
  const vec4 bottom = mix(sampleReduced(lower + ivec2(0, 1), extent), sampleReduced(lower + ivec2(1, 1), extent), fraction.x);
  return mix(top, bottom, fraction.y);
}
