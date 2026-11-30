"""Measure the physical Gaussian support of the current Vulkan filters."""

import argparse
from hashlib import sha256
import json
import math
import os
from pathlib import Path
import struct
import subprocess

import numpy as np


# The physical film widths and shader caps come from SpektraVulkanRenderer.cpp
# and the Gaussian loops in SpektraDir, SpektraGrain and SpektraScannerPost.
FILM_EDGE_MM = {"8": 4.8, "35": 35.0, "70": 70.41}
FILTERS = {
    "scanner unsharp": ("scanner-unsharp-radius", 1.0, 256),
    "DIR core": ("dir-diffusion", 1.0, 256),
    "DIR longest tail lobe": ("dir-tail-size", 2.7684, 256),
    "grain final blur": ("grain-final-blur", 1.0, 64),
}

OPTICAL_CASES = {
    "cameraDiffusion": "--camera-diffusion-family pro_mist --camera-diffusion-strength .75",
    "printDiffusion": "--print-diffusion-family black_pro_mist --print-diffusion-strength .75",
    "halation": "--halation-amount 1 --halation-scale 2 --halation-boost 1",
    "scatter": "--scatter-amount .5",
}


def gaussian(sigma, radius):
    x = np.arange(-radius, radius + 1, dtype=np.float64)
    weights = np.exp(-.5 * (x / sigma) ** 2)
    return x, weights


def kernel_report(parameters, long_edges):
    cases = []
    for name, (key, multiplier, cap) in FILTERS.items():
        for film, width_mm in FILM_EDGE_MM.items():
            for pixels in long_edges:
                pitch = width_mm * 1000 / pixels
                physical = parameters[key]["maximum"] * multiplier
                if key == "grain-final-blur":
                    physical *= (width_mm / 35.0) ** .62
                sigma = physical / pitch
                requested = int(np.ceil(3 * sigma))
                radius = min(requested, cap)
                x, weights = gaussian(sigma, radius)
                reference_x, reference_weights = gaussian(sigma, requested)
                mass_fraction = weights.sum() / reference_weights.sum()
                cases.append({
                    "filter": name, "filmFormat": film, "longEdge": pixels, "desiredSigmaUm": physical,
                    "desiredSigmaPixels": sigma, "desiredRadiusPixels": requested, "shaderRadiusPixels": radius,
                    "unscaledWeightFractionKept": float(mass_fraction),
                    "normalizedKernelL1Error": float(2 * (1 - mass_fraction)),
                    "effectiveSigmaUm": float(np.sqrt(np.dot(x ** 2, weights) / weights.sum()) * pitch),
                    "referenceEffectiveSigmaUm": float(
                        np.sqrt(np.dot(reference_x ** 2, reference_weights) / reference_weights.sum()) * pitch),
                })
    return cases


def render_scanner(exe, frame, film, unsharp, physical=False):
    return render(exe, frame, film, f"--halation-amount 0 --scatter-amount 0 --scanner-enabled true "
                  f"--scanner-glare 0 --scanner-mtf 0 --scanner-unsharp-radius 100 --scanner-unsharp-amount {unsharp} "
                  f"{'--scanner-unsharp-physical true' if physical else ''}")


def render(exe, frame, film, options, env=None):
    height, width = frame.shape[:2]
    header = (f"FRAME {width} {height} --stock kodak_portra_400 --film-format {film}"
              " --grain-model off --output-color linear_rec709 "
              f"{options}\n").encode("ascii")
    result = subprocess.run([str(exe), "--native-preview-stream"], input=header + frame.tobytes(),
                            capture_output=True, timeout=90, env=env)
    if result.returncode or len(result.stdout) < 8:
        raise RuntimeError(result.stderr.decode("utf-8", errors="replace"))
    status, length = struct.unpack_from("<II", result.stdout)
    if status or length != frame.nbytes or len(result.stdout) != 8 + length:
        raise RuntimeError(result.stdout[8:4096].decode("utf-8", errors="replace"))
    return np.frombuffer(result.stdout, dtype="<f4", offset=8).reshape(frame.shape)


def measure_optical_scales(exe, long_edges):
    """Measure actual linear output against controls from the same normalized chart."""
    cases = []
    baseline = "--paper kodak_portra_endura --input-color linear_rec2020 "
    for width in sorted(set(long_edges)):
        height = width // 16
        pixels = np.arange(width, dtype=np.float64)
        bar_left, bar_right = .485 * width, .515 * width
        coverage = np.clip(np.minimum(pixels + 1, bar_right) - np.maximum(pixels, bar_left), 0, 1)
        frame = np.ones((height, width, 4), dtype="<f4")
        frame[:, :, :3] = (.08 + .84 * coverage)[None, :, None]
        bar_distance = np.abs(pixels + .5 - width / 2) / width - .015
        outside_bar = coverage == 0
        for film in ("8", "35", "70"):
            control = render(exe, frame, film, baseline + "--halation-amount 0 --scatter-amount 0")
            for name, effect in OPTICAL_CASES.items():
                options = ("--halation-amount 0 " if name != "halation" else "")
                options += ("--scatter-amount 0 " if name != "scatter" else "") + effect
                result = render(exe, frame, film, baseline + options)
                if not np.isfinite(result).all() or not np.array_equal(result[..., 3], frame[..., 3]):
                    raise ValueError(f"Invalid RGB or altered alpha for {name}, {film} mm at edge {width}.")
                row = slice(height // 2 - 2, height // 2 + 2)
                delta = result[row, :, :3].astype(np.float64) - control[row, :, :3]
                response = np.mean(np.abs(delta), axis=(0, 2))
                off_bar = response[outside_bar]
                distances_um = bar_distance[outside_bar] * FILM_EDGE_MM[film] * 1000
                mass = float(off_bar.sum())
                if mass <= 1e-7:
                    raise ValueError(f"No measurable off-bar response for {name}, {film} mm at edge {width}.")
                cases.append({
                    "effect": name, "filmFormat": film, "longEdge": width, "rows": height,
                    "meanAbsRgbDelta": float(response.mean()),
                    "peakAbsRgbDelta": float(response.max()),
                    "offBarAbsRgbIntegrated": mass / width,
                    "offBarAbsRgbRmsMicrometers": float(np.sqrt(np.dot(distances_um ** 2, off_bar) / mass)),
                })
    return cases


def measure_scanner(exe, long_edges, physical=False):
    cases = []
    for film, width_mm in FILM_EDGE_MM.items():
        for width in long_edges:
            frame = np.full((32, width, 4), .25, dtype="<f4")
            frame[:, :, 3] = 1
            frame[:, width // 2, :3] = .5  # A vertical impulse isolates the horizontal blur.
            plain = render_scanner(exe, frame, film, 0)
            sharpened = render_scanner(exe, frame, film, 1, physical)
            if not np.isfinite(sharpened).all() or not np.array_equal(plain[..., 3], sharpened[..., 3]):
                raise ValueError("Scanner impulse produced invalid RGB or altered alpha.")
            offset = np.arange(width) - width // 2
            response = np.abs(sharpened[16, :, 1].astype(np.float64) - plain[16, :, 1])
            response[width // 2] = 0
            nonzero = response > max(3e-8, response.max() * 1e-3)
            if not nonzero.any():
                raise ValueError(f"No measurable scanner response for film {film} at edge {width}.")
            active = np.where(nonzero, response, 0)
            effective_sigma = np.sqrt(np.dot(offset ** 2, active) / active.sum()) * width_mm * 1000 / width
            radius = int(np.max(np.abs(offset[nonzero])))
            if not physical and radius > 256:
                raise ValueError(f"Scanner impulse extends beyond the checked shader cap by {radius - 256} pixels.")
            case = {
                "filmFormat": film, "longEdge": width, "measurableRadiusPixels": radius,
                "measuredSigmaUm": float(effective_sigma), "peakOffCentreResponse": float(response.max()),
            }
            if physical:
                pixel_pitch = width_mm * 1000 / width
                sigma = 100 / pixel_pitch
                kernel = np.where(np.abs(offset) <= math.ceil(3 * sigma), np.exp(-.5 * (offset / sigma) ** 2), 0)
                kernel[width // 2] = 0
                ideal = kernel / kernel.sum()
                ideal_sigma = np.sqrt(np.dot(offset ** 2, ideal)) * pixel_pitch
                l1 = float(np.sum(np.abs(active / active.sum() - ideal)))
                impulse = float(plain[16, width // 2, 1]) - float(plain[16, 0, 1])
                expected_energy = abs(impulse) * (kernel.sum() / (kernel.sum() + 1))
                energy_error = abs(active.sum() / expected_energy - 1)
                applies = math.ceil(3 * sigma) > 256
                if applies and (abs(effective_sigma / ideal_sigma - 1) > .012 or l1 > .012 or energy_error > .012):
                    raise ValueError(f"Wide unsharp differs from its physical reference: {case}, {ideal_sigma=}, {l1=}, {energy_error=}.")
                if not applies and not np.array_equal(sharpened, render_scanner(exe, frame, film, 1)):
                    raise ValueError(f"Wide unsharp changed a kernel that already fits in the direct path: {case}.")
                case.update(widePath=applies, referenceSigmaUm=float(ideal_sigma), normalizedL1=l1, relativeEnergyError=float(energy_error))
            cases.append(case)
    return cases


DIR_TAIL_LOBES = ((0.5360, 0.1633), (1.5236, 0.6496), (2.7684, 0.1870))
ISOLATED_SCAN = ("--mode scan --input-color linear_rec709 --scanner-enabled false "
                 "--halation-amount 0 --scatter-amount 0")


def normalized_gaussian(sigma, cap=None):
    radius = math.ceil(3 * sigma)
    if cap is not None:
        radius = min(radius, cap)
    _, weights = gaussian(sigma, radius)
    return weights / weights.sum()


def measure_dir(exe, long_edges, physical=False):
    """Compare the real scan's off-centre response with the finite DIR kernels."""
    cases = []
    base_um, tail_um, tail_weight = 100, 250, .75
    options = f"{ISOLATED_SCAN} --dir-amount 1 --dir-diffusion {base_um}"
    for film, width_mm in FILM_EDGE_MM.items():
        for width in long_edges:
            pitch = width_mm * 1000 / width
            centre = width // 2
            colors = np.full((16, width, 4), .18, dtype="<f4")
            colors[:, :, 3] = .625
            offset = np.arange(width) - centre
            side = offset != 0
            for tail in (False, True):
                settings = f"{options} --dir-tail-size {tail_um} --dir-tail-weight {tail_weight if tail else 0}"
                args = f"{settings} --dir-physical true" if physical else settings
                wide_path = math.ceil(3 * max(base_um, tail_um * DIR_TAIL_LOBES[-1][0] if tail else 0) / pitch) > 256
                impulse = colors.copy()
                # Spread wide tails over a high-signal line so floating-point
                # noise in the final scan does not dominate the second moment.
                impulse[:, centre, :3] += .60 if physical and wide_path else .08
                flat = render(exe, colors, film, args)
                result = render(exe, impulse, film, args)
                if not np.isfinite(result).all() or not np.array_equal(result[..., 3], colors[..., 3]):
                    raise ValueError(f"Invalid DIR scan for {film} mm at {width}.")
                response = (result[8, :, :3].astype(np.float64) - flat[8, :, :3])[side]
                # At the impulse's own pixel the unblurred exposure also
                # changes. Off centre, only the DIR correction changes.
                mass = response.sum(axis=0)
                if np.min(np.abs(mass)) < 1e-4:
                    raise ValueError(f"DIR impulse has too little signal: {film=}, {width=}, {tail=}, {mass=}")
                shaped = response / mass
                capped, uncapped = (
                    dir_profile(offset, base_um / pitch, tail_um / pitch, tail_weight if tail else 0, cap)[side]
                    for cap in (256, None)
                )
                capped /= capped.sum()
                uncapped /= uncapped.sum()
                expected = uncapped if physical else capped
                sigma = np.sqrt((offset[side, None] ** 2 * shaped).sum(axis=0)) * pitch
                capped_sigma = math.sqrt(np.dot(offset[side] ** 2, capped)) * pitch
                uncapped_sigma = math.sqrt(np.dot(offset[side] ** 2, uncapped)) * pitch
                expected_sigma = uncapped_sigma if physical else capped_sigma
                l1 = np.abs(shaped - expected[:, None]).sum(axis=0)
                if physical and not wide_path and not np.array_equal(result, render(exe, impulse, film, settings)):
                    raise ValueError(f"Wide DIR changed a kernel that fits in the original path: {film=}, {width=}, {tail=}.")
                case = {
                    "mode": "tail_mixture" if tail else "core", "filmFormat": film, "longEdge": width,
                    "channelResponse": mass.tolist(), "measuredSigmaUm": sigma.tolist(),
                    "cappedReferenceSigmaUm": capped_sigma, "uncappedReferenceSigmaUm": uncapped_sigma,
                    "maxNormalizedL1": float(l1.max()), "widePath": physical and wide_path,
                }
                sigma_tolerance = .04 if physical and wide_path else .03
                if (not np.isfinite(shaped).all() or not np.isfinite(sigma).all()
                        or np.max(np.abs(sigma / expected_sigma - 1)) > sigma_tolerance
                        or l1.max() > .03):
                    raise ValueError(f"DIR response differs from the finite CPU reference: {case}")
                cases.append(case)
    return cases


def dir_profile(offset, base_sigma, tail_sigma, tail_weight, cap):
    def sample(sigma):
        kernel = normalized_gaussian(sigma, cap)
        radius = kernel.size // 2
        positions = offset + radius
        visible = (positions >= 0) & (positions < kernel.size)
        return np.where(visible, kernel[np.clip(positions, 0, kernel.size - 1)], 0)

    base = sample(base_sigma)
    if tail_weight == 0:
        return base
    return (1 - tail_weight) * base + tail_weight * sum(
        amplitude * sample(tail_sigma * multiplier) for multiplier, amplitude in DIR_TAIL_LOBES
    )


def measure_grain(exe, long_edges, density=False):
    """Convolve seeded production grain independently in scan or film-density space."""
    cases = []
    options = f"{ISOLATED_SCAN} --dir-amount 0"
    grain = ("--grain-model production --grain-seed 455 --grain-amount .08 "
             "--grain-sublayers false --grain-dye-cloud-blur 0 --grain-microstructure 0")
    env = None
    if density:
        env = {key: value for key, value in os.environ.items() if not key.upper().startswith("SPEKTRAFILM_")}
        # The Vulkan grain pass writes its final CMY densities directly to the
        # destination when the downstream print/scan pass is disabled.
        env["SPEKTRAFILM_VULKAN_PRINT_SCAN_PASS"] = "0"
        grain += " --grain-amount 1 --grain-saturation 1"
    for film, width_mm in FILM_EDGE_MM.items():
        for width in long_edges:
            colors = np.full((40, width, 4), .18, dtype="<f4")
            rows, columns = np.ogrid[:40, :width]
            colors[:, :, 3] = np.where((columns // 11 + rows // 7) % 2, .125, .875)
            flat = render(exe, colors, film, options, env)
            immediate = render(exe, colors, film, f"{options} {grain} --grain-final-blur 0", env)
            blurred = render(exe, colors, film, f"{options} {grain} --grain-final-blur 25", env)
            if not all(np.isfinite(frame).all() and np.array_equal(frame[..., 3], colors[..., 3])
                       for frame in (flat, immediate, blurred)):
                raise ValueError(f"Invalid production grain scan for {film} mm at {width}.")
            pitch = width_mm * 1000 / width
            desired_sigma = 25 * (width_mm / 35) ** .62 / pitch
            kernel = normalized_gaussian(desired_sigma, 64) if desired_sigma > .4 else np.ones(1)
            reference = immediate[..., :3].astype(np.float64) - flat[..., :3]
            observed = blurred[..., :3].astype(np.float64) - flat[..., :3]
            expected = reference
            radius = kernel.size // 2
            if radius:
                for axis in (0, 1):
                    padding = [(0, 0)] * expected.ndim
                    padding[axis] = (radius, radius)
                    padded = np.pad(expected, padding, mode="edge")
                    expected = np.apply_along_axis(lambda row: np.convolve(row, kernel, mode="valid"), axis, padded)
            # The film scan is nonlinear even with linear RGB encoding.
            # For a small flat-field excursion, compare the centred pattern
            # and RMS gain. Report the mean residual separately.
            expected_pattern = expected - expected.mean(axis=(0, 1))
            observed_pattern = observed - observed.mean(axis=(0, 1))
            expected_rms = np.sqrt((expected_pattern ** 2).mean(axis=(0, 1)))
            observed_rms = np.sqrt((observed_pattern ** 2).mean(axis=(0, 1)))
            if min(expected_rms.min(), observed_rms.min()) < 1e-6:
                raise ValueError(f"Production grain has too little measurable signal: {film=}, {width=}.")
            gain = observed_rms / expected_rms
            peak_error = float(np.max(np.abs(observed - expected)))
            if density and peak_error > 1e-5:
                raise ValueError(f"Production grain density differs from the CPU convolution: {film=}, {width=}, {peak_error=}")
            correlation = (expected_pattern * observed_pattern).mean(axis=(0, 1)) / (expected_rms * observed_rms)
            if not np.isfinite(correlation).all() or correlation.min() < .985 or np.max(np.abs(gain - 1)) > .15:
                raise ValueError(f"Production grain differs from the finite CPU reference: "
                                 f"{film=}, {width=}, {gain=}, {correlation=}")
            indices = np.arange(-radius, radius + 1)
            cap_sigma = math.sqrt(np.dot(indices ** 2, kernel)) * pitch
            cases.append({
                "filmFormat": film, "longEdge": width, "shaderRadiusPixels": radius,
                "desiredSigmaUm": desired_sigma * pitch, "finiteReferenceSigmaUm": cap_sigma,
                "minimumChannelCorrelation": float(correlation.min()), "channelRmsGain": gain.tolist(),
                "meanRgbResidual": (observed - expected).mean(axis=(0, 1)).tolist(),
                "maxAbsoluteResidual": peak_error,
            })
    return cases


def prototype_tent_kernels(kernels):
    """Compare phase-aligned tent reduction and interpolation with the exact 1D kernel."""
    cases = []
    for case in kernels:
        sigma = case["desiredSigmaPixels"]
        cap = case["shaderRadiusPixels"]
        if case["desiredRadiusPixels"] <= cap:
            continue
        scale = 2 ** math.ceil(math.log2(3 * sigma / cap))
        safe_width = math.ceil(4.5 * sigma) + 2 * scale
        axis = np.arange(-safe_width, safe_width + 1, dtype=np.float64)
        coarse = np.arange(math.floor(axis[0] / scale) - 1, math.ceil(axis[-1] / scale) + 1) * scale + (scale - 1) * .5
        coarse_sigma = sigma / scale
        radius = math.ceil(3 * coarse_sigma)
        weights = gaussian(coarse_sigma, radius)[1]
        weights /= weights.sum()
        errors = {"massError": 0., "centroidErrorPixels": 0., "sigmaRelativeError": 0., "l1Error": 0.}
        for phase in sorted({0, scale // 4, scale // 2, scale - 1}):
            impulse = np.maximum(0, 1 - np.abs(coarse - phase) / scale) / scale
            restored = np.interp(axis, coarse, np.convolve(impulse, weights, mode="same"))
            offset = axis - phase
            reference = np.exp(-.5 * (offset / sigma) ** 2) * (np.abs(offset) <= math.ceil(3 * sigma))
            reference /= reference.sum()
            mass = restored.sum()
            restored /= mass
            measured_sigma = np.sqrt(np.dot(offset ** 2, restored))
            reference_sigma = np.sqrt(np.dot(offset ** 2, reference))
            phase_errors = {
                "massError": abs(float(mass) - 1),
                "centroidErrorPixels": abs(float(np.dot(offset, restored))),
                "sigmaRelativeError": abs(float(measured_sigma / reference_sigma) - 1),
                "l1Error": float(np.abs(restored - reference).sum()),
            }
            for key, value in phase_errors.items():
                errors[key] = max(errors[key], value)
        if (errors["massError"] > 1e-10 or errors["centroidErrorPixels"] > 1e-9
                or errors["sigmaRelativeError"] > .004 or errors["l1Error"] > .0025):
            raise ValueError(f"Phase-aligned blur prototype exceeds its centered impulse tolerance: {case}, {errors}")
        cases.append({
            "filter": case["filter"], "filmFormat": case["filmFormat"], "longEdge": case["longEdge"],
            "scale": scale, "coarseRadiusPixels": radius, **errors,
        })
    return cases


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--renderer", required=True, type=Path)
    parser.add_argument("--edge", action="append", type=int)
    parser.add_argument("--measure-scanner", action="store_true")
    parser.add_argument("--wide-scanner", action="store_true", help="Measure opt-in Vulkan scanner radius and compare with the finite Gaussian.")
    parser.add_argument("--measure-optical-scales", action="store_true")
    parser.add_argument("--measure-dir", action="store_true", help="Compare real Vulkan DIR with the finite CPU reference.")
    parser.add_argument("--wide-dir", action="store_true", help="Compare opt-in wide DIR with the uncapped CPU reference.")
    parser.add_argument("--measure-production-grain", action="store_true", help="Compare the seeded grain pattern with a CPU convolution.")
    parser.add_argument("--measure-grain-density", action="store_true", help="Compare pre-scan CMY density samples to a CPU convolution.")
    parser.add_argument("--prototype-tent", action="store_true", help="Check an isolated CPU multiscale reference.")
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    edges = args.edge or [1200, 4096, 6000]
    if any(edge < 512 or edge > 16384 for edge in edges):
        parser.error("Use long edges from 512 to 16,384 pixels.")
    exe = args.renderer.resolve(strict=True)
    description = json.loads(subprocess.check_output([str(exe), "--describe"], timeout=20))
    parameters = {item["key"]: item for item in description["parameters"]}
    result = {"parameterContract": description["parameterContract"], "kernels": kernel_report(parameters, edges)}
    if args.measure_scanner:
        result["scannerImpulse"] = measure_scanner(exe, edges)
    if args.wide_scanner:
        result["wideScannerImpulse"] = measure_scanner(exe, edges, physical=True)
    if args.measure_optical_scales:
        result["rendererSha256"] = sha256(exe.read_bytes()).hexdigest()
        result["opticalScales"] = measure_optical_scales(exe, edges)
    if args.measure_dir or args.wide_dir or args.measure_production_grain or args.measure_grain_density:
        result["rendererSha256"] = sha256(exe.read_bytes()).hexdigest()
        result["shaderSha256"] = {shader.name: sha256(shader.read_bytes()).hexdigest()
                                  for shader in sorted((exe.parent / "shaders").glob("*.spv"))}
    if args.measure_dir:
        result["dirImpulse"] = measure_dir(exe, edges)
    if args.wide_dir:
        result["wideDirImpulse"] = measure_dir(exe, edges, physical=True)
    if args.measure_production_grain:
        result["productionGrain"] = measure_grain(exe, edges)
    if args.measure_grain_density:
        result["productionGrainDensity"] = measure_grain(exe, edges, density=True)
    if args.prototype_tent:
        result["prototypeTent"] = prototype_tent_kernels(result["kernels"])
    with args.output.open("x", encoding="utf-8") as output:
        json.dump(result, output, indent=2, allow_nan=False)
        output.write("\n")


if __name__ == "__main__":
    main()
