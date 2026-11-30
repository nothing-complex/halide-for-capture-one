"""Exercise the Vulkan binary frame bridge without opening Capture One."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import time
from tempfile import TemporaryDirectory

import numpy as np


def source_frame(path):
    if path:
        from PIL import Image, ImageOps

        with Image.open(path) as image:
            image = ImageOps.exif_transpose(image).convert("RGB")
            image.thumbnail((720, 720))
            rgb = np.asarray(image, dtype=np.float32) / 255
    else:
        y, x = np.mgrid[0:1:256j, 0:1:384j].astype(np.float32)
        checker = (np.floor(x * 12) + np.floor(y * 8)) % 2
        rgb = np.stack((x, y, 0.2 + 0.6 * checker), axis=-1).astype(np.float32)
    return np.concatenate((rgb, np.ones((*rgb.shape[:2], 1), np.float32)), axis=-1)


def render(exe, frame, options):
    height, width = frame.shape[:2]
    start = time.monotonic()
    result = subprocess.run(
        [str(exe), str(width), str(height), *options.split()],
        input=frame.astype("<f4", copy=False).tobytes(),
        capture_output=True,
        timeout=20,
    )
    if result.returncode:
        raise RuntimeError(result.stderr.decode("utf-8", errors="replace"))
    if len(result.stdout) != frame.nbytes:
        raise AssertionError("Unexpected output byte count")
    pixels = np.frombuffer(result.stdout, dtype="<f4").reshape(frame.shape)
    if not np.isfinite(pixels).all():
        raise AssertionError("Non-finite output")
    np.testing.assert_array_equal(pixels[..., 3], frame[..., 3])
    return pixels, time.monotonic() - start


def reference_crop(frame, scale=1.2, x_shift=0.04, y_shift=-0.03):
    height, width = frame.shape[:2]
    x = (width / 2) + (np.arange(width) + 0.5 - width / 2 + width * x_shift) / scale - 0.5
    y = (height / 2) + (np.arange(height) + 0.5 - height / 2 + height * y_shift) / scale - 0.5
    x0, y0 = np.floor(x).astype(int), np.floor(y).astype(int)
    tx = (x - x0)[None, :, None]
    ty = (y - y0)[:, None, None]
    top = (1 - tx) * frame[y0[:, None], x0] + tx * frame[y0[:, None], x0 + 1]
    bottom = (1 - tx) * frame[y0[:, None] + 1, x0] + tx * frame[y0[:, None] + 1, x0 + 1]
    return ((1 - ty) * top + ty * bottom).astype(np.float32)


def frame_request(frame, options, verb="FRAME"):
    height, width = frame.shape[:2]
    return f"{verb} {width} {height} {options}\n".encode("ascii") + frame.astype("<f4", copy=False).tobytes()


def validated_run(args, packet, env, timeout):
    import msvcrt

    with TemporaryDirectory(dir=Path.cwd()) as settings:
        settings_file = Path(settings, "vk_layer_settings.txt")
        log = Path(settings, "layer.log")
        settings_file.write_text(
            "khronos_validation.validate_sync = true\n"
            "khronos_validation.debug_action = VK_DBG_LAYER_ACTION_LOG_MSG\n"
            "khronos_validation.report_flags = info,warn,error\n"
            f"khronos_validation.log_filename = {log}\n", encoding="utf-8")
        env = {**env, "VK_INSTANCE_LAYERS": "VK_LAYER_KHRONOS_validation",
               "VK_LAYER_SETTINGS_PATH": str(settings_file)}
        if sdk := env.get("VULKAN_SDK"):
            env["VK_LAYER_PATH"] = str(Path(sdk, "Bin"))
        read_fd, write_fd = os.pipe()
        with os.fdopen(read_fd, "rb") as pipe:
            try:
                handle = msvcrt.get_osfhandle(write_fd)
                os.set_handle_inheritable(handle, True)
                env["SPEKTRAFILM_REPLY_PIPE"] = str(handle)
                startup = subprocess.STARTUPINFO(lpAttributeList={"handle_list": [handle]})
                child = subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                         startupinfo=startup, env=env, close_fds=True)
            finally:
                os.close(write_fd)
            with child, ThreadPoolExecutor(max_workers=1) as pool:
                output = pool.submit(pipe.read)
                try:
                    stdout, stderr = child.communicate(packet, timeout=timeout)
                except BaseException:
                    child.kill()
                    child.communicate()
                    raise
                pixels = output.result(timeout=timeout)
        diagnostics = (stdout + stderr).decode(errors="replace")
        if log.exists():
            diagnostics += log.read_text(errors="replace")
        assert "Current Enables: VK_VALIDATION_FEATURE_ENABLE_SYNCHRONIZATION_VALIDATION_EXT" in diagnostics, diagnostics
        assert "Validation Error" not in diagnostics and "SYNC-HAZARD" not in diagnostics, diagnostics
        return subprocess.CompletedProcess(args, child.returncode, pixels, diagnostics.encode())


def check_validation_transport(exe, base):
    frame = source_frame(None)[::16, ::16].copy()
    height, width = frame.shape[:2]
    args = [str(exe), str(width), str(height), *base.split()]
    baseline = subprocess.run(args, input=frame.tobytes(), capture_output=True, check=True, timeout=30)
    assert len(baseline.stdout) == frame.nbytes
    replies = struct.pack("<II", 0, frame.nbytes) + baseline.stdout
    for mode in ("one-shot", "--stream", "--export-stream", "--native-preview-stream"):
        single = mode == "one-shot"
        result = validated_run(args if single else [str(exe), mode],
                               frame.tobytes() if single else frame_request(frame, base), os.environ, 30)
        result.check_returncode()
        assert result.stdout == (baseline.stdout if single else replies), mode
        print(f"{mode}: exact frame bytes with Vulkan synchronization validation active")


def run_stream(exe, request, exit_code=0, mode="--stream", env=None, timeout=20, validation=False):
    args = [str(exe), mode]
    result = (validated_run(args, request, env or os.environ, timeout) if validation
              else subprocess.run(args, input=request, capture_output=True, timeout=timeout, env=env))
    if result.returncode != exit_code:
        raise AssertionError(f"Expected renderer exit {exit_code}, got {result.returncode}: {result.stderr!r}")
    offset = 0
    replies = []
    while offset < len(result.stdout):
        if len(result.stdout) - offset < 8:
            raise AssertionError("Truncated reply header")
        status, length = struct.unpack_from("<II", result.stdout, offset)
        offset += 8
        if status not in (0, 1) or length > len(result.stdout) - offset:
            raise AssertionError(f"Invalid reply header: status {status}, length {length}")
        if status == 1 and not 1 <= length <= 4096:
            raise AssertionError(f"Invalid error length: {length}")
        replies.append((status, result.stdout[offset:offset + length]))
        offset += length
    return replies


def check_independent_optics(exe, validation=False):
    frame = source_frame(None)
    frame[..., 3] = np.linspace(0, 1, frame.shape[1], dtype=np.float32)
    base = "--mode optics_only --input-color srgb --output-color srgb"
    neutral, _ = render(exe, frame, base)
    np.testing.assert_allclose(neutral, frame, rtol=1e-4, atol=2e-5)
    bypassed, _ = render(exe, frame, base + " --film-exposure 3 --grain-model production --halation-amount 2")
    np.testing.assert_array_equal(neutral, bypassed)

    rec2020 = frame.copy()
    rec2020[0, 0, :3] = (-0.025, 1.1, 0.4)
    matrix = np.array(((1.660491002, -0.587641139, -0.072849863),
                       (-0.124550475, 1.132899897, -0.008349423),
                       (-0.018150763, -0.100578898, 1.118729661)), dtype=np.float32)
    expected = rec2020[..., :3] @ matrix.T
    linear, _ = render(exe, rec2020, "--mode optics_only --input-color linear_rec2020 --output-color linear_rec709")
    np.testing.assert_allclose(linear[..., :3], expected, rtol=3e-4, atol=3e-4)
    gamma24, _ = render(exe, rec2020, "--mode optics_only --input-color linear_rec2020 --output-color rec709_gamma24")
    np.testing.assert_allclose(np.sign(gamma24[..., :3]) * np.abs(gamma24[..., :3]) ** 2.4,
                               linear[..., :3], rtol=2e-5, atol=2e-6)

    diffuse = "--camera-diffusion-family pro_mist --camera-diffusion-strength 1.5"
    lens = "--lens-distortion -0.18 --lens-vignette 1 --lens-fringe 0.02"
    flat = frame.copy()
    flat[..., :3] = (0.62, 0.37, 0.81)
    for options in (diffuse, "--lens-distortion -0.18", "--lens-fringe 0.02"):
        uniform, _ = render(exe, flat, base + " " + options)
        np.testing.assert_allclose(uniform[..., :3], flat[..., :3], rtol=1e-4, atol=2e-5)
        textured, _ = render(exe, frame, base + " " + options)
        assert np.max(np.abs(neutral[..., :3] - textured[..., :3])) > 1e-4, options
    outputs = [neutral]
    for options in (diffuse, lens, diffuse + " " + lens):
        effect, _ = render(exe, frame, base + " " + options)
        assert all(np.mean(np.abs(effect[..., :3] - previous[..., :3])) > 1e-4 for previous in outputs)
        outputs.append(effect)

    full = np.asarray(outputs[-1])
    tiled = {
        **os.environ, "SPEKTRAFILM_VULKAN_TILE_MODE": "tiled",
        "SPEKTRAFILM_VULKAN_TILE_WIDTH": "128", "SPEKTRAFILM_VULKAN_TILE_HEIGHT": "128",
    }
    replies = run_stream(exe, frame_request(frame, base + " " + diffuse + " " + lens),
                         mode="--export-stream", env=tiled, validation=validation)
    assert len(replies) == 1 and replies[0][0] == 0, [(code, len(payload)) for code, payload in replies]
    tile_output = np.frombuffer(replies[0][1], dtype="<f4").reshape(frame.shape)
    np.testing.assert_array_equal(tile_output[..., 3], frame[..., 3])
    np.testing.assert_allclose(tile_output, full, rtol=1e-4, atol=5e-5)
    print("Independent optics preserved high-depth colour and alpha, bypassed film controls, "
          "and matched the full-frame output across export tiles.")


def check_stream(exe, frame, base):
    small = frame[::8, ::8].copy()
    small[..., 3] = np.linspace(0, 1, small.shape[1], dtype=np.float32)
    different = small * np.float32(0.65)
    nonfinite = different.copy()
    nonfinite.flat[1] = np.nan
    baseline, _ = render(exe, small, base)
    alternate, _ = render(exe, different, base)
    reuse = f"REUSE {base}\n".encode("ascii")
    max_length_line = reuse[:-1].ljust(16384, b" ") + b"\n"

    replies = run_stream(exe, b"".join((
        reuse,
        frame_request(small, base),
        max_length_line,
        b"REUSE --output-color\n",
        frame_request(different, "--unknown-option 1"),
        frame_request(nonfinite, base),
        reuse,
        frame_request(different, base),
        reuse,
        b"QUIT invalid\n",
        b"QUIT\n",
    )))
    expected_errors = {
        0: b"Send a FRAME",
        3: b"Each setting needs a value",
        4: b"Unknown setting",
        5: b"Invalid input pixel",
        9: b"QUIT does not take arguments",
    }
    expected_frames = {1: baseline, 2: baseline, 6: baseline, 7: alternate, 8: alternate}
    assert len(replies) == 11, replies
    for index, error in expected_errors.items():
        status, payload = replies[index]
        assert status == 1 and error in payload, (index, status, payload)
    for index, expected in expected_frames.items():
        status, payload = replies[index]
        assert status == 0 and len(payload) == small.nbytes, (index, status, len(payload))
        pixels = np.frombuffer(payload, dtype="<f4").reshape(small.shape)
        np.testing.assert_array_equal(pixels, expected)
    assert replies[-1] == (0, b"")
    assert run_stream(exe, b"") == []
    assert run_stream(exe, frame_request(small, base)) == [(0, replies[1][1])]

    for request, error in (
        (b"FRAME 2048 2048\n", b"up to 1,048,576 pixels"),
        (b"FRAME 1 1\nshort", b"wrong byte length"),
        (b"FRAME 1 1 --bad 1\nshort", b"wrong byte length"),
        (b"REUSE\0\n", b"ASCII text"),
        (max_length_line[:-1] + b" \n", b"exceeds 16 KB"),
        (b"REUSE", b"before its line break"),
    ):
        failure = run_stream(exe, request, exit_code=1)
        assert len(failure) == 1 and failure[0][0] == 1 and error in failure[0][1], failure
    print("Stream validated persistent rendering, bounded input, error recovery, QUIT, and EOF")


def run_numbered_preview(exe, commands, exit_code=0, env=None, timeout=20):
    result = subprocess.run([str(exe), "--native-preview-stream"], input=b"HELLO 2\n" + commands,
                            capture_output=True, env=env, timeout=timeout)
    assert result.returncode == exit_code, result.stderr
    status, length = struct.unpack_from("<II", result.stdout)
    capabilities = json.loads(result.stdout[8:8 + length])
    assert status == 0 and capabilities["protocol"] == 2
    assert capabilities["requestHeaderBytes"] == 16 and capabilities["floatLayout"] == "rgba32f"
    assert capabilities["packedDisplay"] and capabilities["packedLayout"] == "bgra8"
    assert capabilities["gpuPlanSchema"] == 1
    replies = []
    offset = 8 + length
    while offset < len(result.stdout):
        status, length, request = struct.unpack_from("<IIQ", result.stdout, offset)
        offset += 16
        assert length <= len(result.stdout) - offset
        replies.append((request, status, result.stdout[offset:offset + length]))
        offset += length
    return capabilities, replies


def check_gpu_memory_plans(exe, base):
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("SPEKTRAFILM_")}
    opts = f"{base} --halation-amount 0 --scatter-amount 0 --grain-model off"
    commands = (
        f"REQUEST 1 PLAN 1280 960 FLOAT {opts}\n"
        f"REQUEST 2 PLAN 8192 6144 FLOAT {opts}\n"
        f"REQUEST 3 PLAN 8192 6144 PACKED {opts}\n"
        f"REQUEST 4 PLAN 1280 960 REGION {opts}\n"
        "REQUEST 5 QUIT\n"
    )
    caps, replies = run_numbered_preview(exe, commands.encode("ascii"), env=env)
    assert caps["gpuPlanLayouts"] is True and all(reply[1] == 0 for reply in replies), replies
    full, floating, packed, regional = (json.loads(reply[2]) for reply in replies[:-1])
    assert full["estimatedTiledScratchBytes"] == 0 and full["estimatedAdmissionBytes"] == full["estimatedFullFrameBytes"]
    assert floating["estimatedAdmissionBytes"] < packed["estimatedAdmissionBytes"] < packed["estimatedFullFrameBytes"]
    assert regional["estimatedTiledScratchBytes"] > 0
    stacked = f"{opts} --film-format super8 --halation-amount .7 --scanner-enabled true --scanner-mtf 60"
    chart = np.full((1537, 2049, 4), (.22, .3, .44, 1), dtype="<f4")
    chart[:, ::37, :3] *= 1.4
    packet = (f"REQUEST 1 PLAN 2049 1537 PACKED {stacked}\n".encode("ascii")
              + b"REQUEST 2 " + frame_request(chart, stacked, "FRAME8") + b"REQUEST 3 METRICS\n"
              + f"REQUEST 4 PLAN 2049 1537 PACKED {opts}\n".encode("ascii")
              + f"REQUEST 5 REUSE8 2049 1537 {opts}\nREQUEST 6 METRICS\nREQUEST 7 QUIT\n".encode("ascii"))
    tiled = {**env, "SPEKTRAFILM_VULKAN_TILE_MODE": "tiled",
             "SPEKTRAFILM_VULKAN_TRANSIENT_BUDGET_MB": "1536"}
    _, replies = run_numbered_preview(exe, packet, env=tiled, timeout=60)
    assert [reply[1] for reply in replies] == [0] * 7, [(row[0], row[1], row[2][:500]) for row in replies if row[1]]
    for plan, metrics in ((replies[0], replies[2]), (replies[3], replies[5])):
        estimate = json.loads(plan[2])
        actual = json.loads(metrics[2])
        assert actual["tiled"] and actual["transientCachedBytes"] <= estimate["estimatedAdmissionBytes"], (estimate, actual)
        assert estimate["estimatedAdmissionBytes"] == (estimate["estimatedTiledScratchBytes"]
            + estimate["estimatedTiledFixedAndSourceBytes"] + estimate["retainedBytes"])
        print(f"GPU tiled reservation {estimate['estimatedAdmissionBytes']} bytes, measured cache "
              f"{actual['transientCachedBytes']} bytes, prior residency {estimate['retainedBytes']} bytes")
    assert json.loads(replies[3][2])["retainedBytes"] > 0
    print(f"50 MP cold estimates: full {packed['estimatedFullFrameBytes']}, "
          f"packed {packed['estimatedAdmissionBytes']}, float {floating['estimatedAdmissionBytes']} bytes")


def check_numbered_stream(exe, frame, base):
    def numbered(commands, exit_code=0):
        return run_numbered_preview(exe, commands, exit_code)[1]

    small = frame[np.arange(12)[:, None] % frame.shape[0], np.arange(13) % frame.shape[1]]
    upload = b"REQUEST 7 " + frame_request(small, base)
    same_frame = f"REQUEST 10 REUSE 13 12 {base}\n".encode("ascii")
    replies = numbered(upload + b"REQUEST 8 REUSE 12 13\n" + same_frame
                       + f"REQUEST 11 REUSE8 13 12 {base}\n".encode("ascii")
                       + b"REQUEST 12 METRICS\nREQUEST 13 QUIT\n")
    assert [(request, status) for request, status, _ in replies] == [(7, 0), (8, 1), (10, 0), (11, 0), (12, 0), (13, 0)]
    assert b"dimensions do not match" in replies[1][2] and replies[0][2] == replies[2][2]
    assert len(replies[0][2]) == small.nbytes and len(replies[3][2]) == small.nbytes // 4
    metrics = json.loads(replies[4][2])
    assert metrics["renderSequence"] == 1 and (metrics["width"], metrics["height"]) == (13, 12)
    assert replies[5][2] == b""
    plans = numbered(f"REQUEST 1 PLAN 13 12 {base}\nREQUEST 2 METRICS\nREQUEST 3 PLAN invalid 12\n".encode("ascii")
                     + upload + f"REQUEST 8 PLAN 13 12 {base}\n".encode("ascii") + same_frame)
    assert [(request, status) for request, status, _ in plans] == [(1, 0), (2, 0), (3, 1), (7, 0), (8, 0), (10, 0)]
    cold, warm = (json.loads(plans[index][2]) for index in (0, 4))
    assert json.loads(plans[1][2])["renderSequence"] == 0
    assert cold["schema"] == warm["schema"] == 1 and cold["adapter"] == warm["adapter"]
    if cold["adapter"] is not None:
        assert len(cold["adapter"]) == 32 and int(cold["adapter"], 16) > 0
        assert 0 <= cold["heap"] == warm["heap"] < 16
        assert 0 < cold["planningBytes"] <= cold["heapCapacityBytes"]
        assert cold["planningBytes"] <= cold["sharedPlanningBytes"] <= cold["heapCapacityBytes"]
        assert cold["retainedBytes"] == 0 and warm["retainedBytes"] > 0
        assert warm["reclaimableBytes"] <= warm["retainedBytes"]
    assert cold["estimatedFullFrameBytes"] == warm["estimatedFullFrameBytes"] == metrics["estimatedFullFrameGpuBytes"]
    assert plans[3][2] == plans[5][2] == replies[0][2]
    for command, request, error in (
        (b"REQUEST 7 METRICS\n", 0, b"repeated renderer request"),
        (b"METRICS\n", 0, b"Expected a numbered"),
        (b"REQUEST 18446744073709551616 METRICS\n", 0, b"Invalid or repeated"),
        (b"REQUEST 8 FRAME 1 1\nshort", 8, b"wrong byte length"),
        (b"REQUEST 8 FRAME 16385 1\n", 8, b"Invalid integer"),
        (b"REQUEST 8 " + b" " * 16384 + b"\n", 0, b"exceeds 16 KB"),
    ):
        frames = numbered(upload + command, exit_code=1)
        assert len(frames) == 2 and frames[0] == replies[0]
        assert frames[1][:2] == (request, 2) and error in frames[1][2], frames[1]
    print("Protocol 2 validated pre-render planning, source reuse, packed output and fatal framing errors")


def check_resource_root(exe, options):
    with TemporaryDirectory(prefix="spektrafilm-resource-probe-") as folder:
        root = Path(folder)
        renderer = root / "renderer"
        renderer.mkdir()
        source = exe.resolve().parent
        binary = renderer / exe.name
        shutil.copyfile(exe, binary)
        shutil.copytree(source / "shaders", renderer / "shaders")
        for filename in ("SpektraHanatos2025Spectra.f32", "SpektraOutputGamutCompression.f32"):
            shutil.copyfile(source / filename, renderer / filename)
        relative = Path("shaders/SpektraFilmExposure.comp.spv")
        fallback = root / "Resources" / relative
        fallback.parent.mkdir(parents=True)
        fallback.write_bytes(b"not a shader")
        args = [str(binary), "1", "1", *options.split()]
        pixel = struct.pack("<4f", .2, .4, .6, 1)
        env = {key: value for key, value in os.environ.items() if not key.upper().startswith("SPEKTRAFILM_")}
        def run(environment):
            return subprocess.run(args, input=pixel, capture_output=True, timeout=20, env=environment)
        expected = run(env)
        assert expected.returncode == 0 and len(expected.stdout) == len(pixel), expected.stderr
        env["SPEKTRAFILM_RESOURCE_DIR"] = str(root / "Resources")
        shadowed = run(env)
        assert shadowed.returncode == 0 and shadowed.stdout == expected.stdout, shadowed.stderr
        adjacent = renderer / relative
        adjacent.replace(fallback)
        missing = run(env)
        assert missing.returncode and not missing.stdout and b"SpektraFilmExposure" in missing.stderr, missing.stderr
    print("Standalone Vulkan uses adjacent assets and refuses a missing shader despite an alternate copy")


def check_export_stream(exe, frame, base):
    small_request = frame_request(frame[::8, ::8].copy(), base)
    assert run_stream(exe, small_request, mode="--export-stream") == run_stream(exe, small_request)

    large = np.tile(frame, (1 + 1025 // frame.shape[0], 1 + 1025 // frame.shape[1], 1))[:1025, :1025].copy()
    request = frame_request(large, base)
    failure = run_stream(exe, b"FRAME 1025 1025\n", exit_code=1)
    assert len(failure) == 1 and failure[0][0] == 1 and b"up to 1,048,576 pixels" in failure[0][1]
    replies = run_stream(exe, request, mode="--export-stream")
    assert len(replies) == 1 and replies[0][0] == 0 and len(replies[0][1]) == large.nbytes
    exported = np.frombuffer(replies[0][1], dtype="<f4").reshape(large.shape)
    assert np.isfinite(exported).all()
    assert np.mean(np.abs(exported[..., :3] - large[..., :3])) > 0.0001
    np.testing.assert_array_equal(exported[..., 3], large[..., 3])

    for request, error in (
        (b"FRAME 16385 1\n", b"Invalid integer"),
        (b"FRAME 10001 10000\n", b"up to 100,000,000 pixels"),
    ):
        failure = run_stream(exe, request, exit_code=1, mode="--export-stream")
        assert len(failure) == 1 and failure[0][0] == 1 and error in failure[0][1]
    (status, capabilities), = run_stream(exe, b"HELLO 1\n", mode="--export-stream")
    contract = json.loads(capabilities)
    assert status == 0 and contract["maxSide"] == 16384 and contract["maxPixels"] == 100_000_000
    print("Export stream accepted a frame above the preview limit and preserved preview color parity")


def check_enlarger_cache(exe, frame, base):
    height, width = 87, 131
    source = frame[np.arange(height)[:, None] % frame.shape[0], np.arange(width) % frame.shape[1]]
    source[..., 3] = np.linspace(.1, .9, width, dtype=np.float32)
    second = source * np.float32(.65)
    optics = f"{base} --enlarger-scale 1.25 --enlarger-x 3 --enlarger-y -5"
    brighter = f"{optics} --print-exposure 0.4"
    border = f"{base} --enlarger-scale 1.25 --enlarger-x 100"
    maximum = f"{base} --enlarger-scale 32 --enlarger-x 3 --enlarger-y -5"
    def reuse(options):
        return f"REUSE {options}\n".encode("ascii")

    requests = (
        (source, optics, frame_request(source, optics), False, True),
        (source, brighter, reuse(brighter), True, True),
        (source, border, reuse(border), False, True),
        (source, maximum, reuse(maximum), False, True),
        (source, base, reuse(base), False, True),
        (source, maximum, reuse(maximum), True, True),
        (source, optics, reuse(optics), False, True),
        (second, optics, frame_request(second, optics), False, True),
        (second, brighter, reuse(brighter), True, True),
        (second, base, reuse(base), False, True),
        (source, base, frame_request(source, base), False, False),
        (source, optics, reuse(optics), False, True),
    )
    replies = run_stream(exe, b"".join(c + b"METRICS\n" for _, _, c, _, _ in requests), mode="--native-preview-stream")
    assert len(replies) == 2 * len(requests) and all(status == 0 for status, _ in replies)
    previous = None
    previous_options = None
    for index, (original, options, _, hit, retained) in enumerate(requests):
        payload = replies[index * 2][1]
        fresh, = run_stream(exe, frame_request(original, options), mode="--export-stream")
        assert fresh == (0, payload), ("cached versus fresh bit parity", index)
        metrics = json.loads(replies[index * 2 + 1][1])
        assert metrics["enlargerCacheHit"] == hit
        assert metrics["enlargerCachedBytes"] == (source.nbytes if retained else 0)
        alternate = metrics["alternateSourceCachedBytes"]
        assert not alternate or alternate >= source.nbytes, metrics
        if not retained:
            assert alternate == 0, metrics
        if hit:
            expected_upload = 0
            if previous_options == base and not alternate:
                expected_upload = source.nbytes
            assert metrics["enlargerMs"] == 0 and metrics["uploadBytes"] == expected_upload and payload != previous, metrics
            if previous_options == base and metrics["dynamicGpuBudget"] and metrics["gpuMemoryBudgetBytes"] >= 256 * 1024 * 1024:
                assert alternate >= source.nbytes, metrics
        elif options != base:
            assert metrics["enlargerMs"] > 0 and metrics["uploadBytes"] >= source.nbytes
        if options == border:
            rgba = np.frombuffer(payload, dtype="<f4").reshape(source.shape)
            assert rgba[0, -1, 3] == 1 and 0 < rgba[height // 2, 0, 3] < 1
        previous = payload
        previous_options = options
    print("Enlarger cache matched twelve fresh renders, retained a small crop through identity and cleared it for a new source")


def check_output_transfers(exe, frame, base):
    small = frame[::8, ::8].copy()
    small[..., 3] = np.linspace(0, 1, small.shape[1], dtype=np.float32)
    transfers = ("srgb", "rec709_gamma24", "linear_rec709")
    commands = "".join(f"REUSE {base} --output-color {name}\n" for name in transfers)
    commands += f"REUSE {base} --output-color adobe_rgb\nREUSE {base}\n"
    request = frame_request(small, base) + commands.encode("ascii")
    replies = run_stream(exe, request)
    assert len(replies) == 6 and all(status == 0 for status, _ in replies[:4]), replies
    assert replies[4][0] == 1 and b"Unknown option value" in replies[4][1]
    assert replies[5] == replies[0]
    default, srgb, gamma24, linear = (
        np.frombuffer(payload, dtype="<f4").reshape(small.shape) for _, payload in replies[:4]
    )
    np.testing.assert_array_equal(default, srgb)
    for name, output in zip(transfers, (srgb, gamma24, linear)):
        standalone, _ = render(exe, small, f"{base} --output-color {name}")
        np.testing.assert_array_equal(output, standalone)
        np.testing.assert_array_equal(output[..., 3], small[..., 3])

    srgb_rgb, gamma24_rgb, linear_rgb = (output[..., :3] for output in (srgb, gamma24, linear))
    magnitude = np.abs(srgb_rgb)
    srgb_decoded = np.copysign(
        np.where(magnitude <= 0.04045, magnitude / 12.92, ((magnitude + 0.055) / 1.055) ** 2.4), srgb_rgb
    )
    gamma24_decoded = np.copysign(np.abs(gamma24_rgb) ** 2.4, gamma24_rgb)
    assert np.max(np.abs(srgb_rgb - gamma24_rgb)) > 0.005
    np.testing.assert_allclose(gamma24_decoded, linear_rgb, rtol=0, atol=3e-6)
    # Upstream generates separate, rounded sRGB and BT.709 matrices for nominally the same primaries.
    np.testing.assert_allclose(srgb_decoded, linear_rgb, rtol=0, atol=2e-4)
    print("Verified sRGB, Rec.709 gamma 2.4, and linear Rec.709 output against their decoded color tolerances")


def check_packed_readback(exe, base):
    clean = {key: value for key, value in os.environ.items() if not key.upper().startswith("SPEKTRAFILM_")}
    height, width = 533, 779  # Odd sides, multiple work groups, and four genuine tiles.
    rng = np.random.default_rng(12471)
    frame = rng.uniform(-0.05, 1.25, (height, width, 4)).astype("<f4")
    alpha_boundaries = ((np.arange(255) + .5) / 255).astype("<f4")
    alpha = np.concatenate(([-.2, 0, 1, 1.3], alpha_boundaries,
                            np.nextafter(alpha_boundaries, np.float32(0)),
                            np.nextafter(alpha_boundaries, np.float32(1)))).astype("<f4")
    frame[..., 3] = np.resize(alpha, (height, width))
    opaque = frame.copy()
    opaque[..., 3] = 1
    cases = (
        ("sRGB full", "legacy", "", frame, False),
        ("Adobe full", "legacy", "--input-color adobe_rgb --auto-exposure true", frame, False),
        ("ProPhoto tiled", "tiled", "--input-color prophoto", frame, False),
        ("linear Rec.2020 tiled", "tiled", "--input-color linear_rec2020 --scanner-enabled true", frame, False),
        ("translucent enlarger full", "legacy", "--enlarger-scale 1.4 --enlarger-x -4", frame, True),
        ("translucent enlarger outside source", "tiled", "--enlarger-scale 1.1 --enlarger-x 18", frame, True),
        ("opaque enlarger full", "legacy", "--enlarger-scale 1.4 --enlarger-x -4", opaque, False),
        ("opaque enlarger outside source", "tiled", "--enlarger-scale 1.1 --enlarger-x 18", opaque, False),
    )
    for name, tiling, extra, source, restores_alpha in cases:
        env = {**clean, "SPEKTRAFILM_VULKAN_TILE_MODE": tiling, "SPEKTRAFILM_VULKAN_TILE_WIDTH": "512",
               "SPEKTRAFILM_VULKAN_TILE_HEIGHT": "512"}
        options = f"{base} --output-color srgb {extra}"
        request = b"FRAME8" + frame_request(source, options)[len(b"FRAME"):]
        request += f"METRICS\nREUSE8 {options}\nREUSE {options}\nMETRICS\nREUSE8 {options}\n".encode("ascii")
        replies = run_stream(exe, request, mode="--native-preview-stream", env=env, timeout=35)
        assert len(replies) == 6 and all(status == 0 for status, _ in replies), name
        packed, packed_metrics, reused, float_bytes, float_metrics, packed_from_float = (data for _, data in replies)
        rgba = np.frombuffer(float_bytes, dtype="<f4").reshape(frame.shape)
        expected = np.empty_like(frame, dtype=np.uint8)
        expected[..., :3] = np.rint(np.clip(rgba[..., 2::-1], 0, 1).astype(np.float64) * 255).astype(np.uint8)
        expected[..., 3] = np.rint(np.clip(source[..., 3], 0, 1) * np.float32(255)).astype(np.uint8)
        np.testing.assert_array_equal(np.frombuffer(packed, dtype=np.uint8).reshape(frame.shape), expected, err_msg=name)
        assert packed == reused == packed_from_float, name
        render_metrics, reference_metrics = json.loads(packed_metrics), json.loads(float_metrics)
        assert render_metrics["tiled"] == reference_metrics["tiled"] == (tiling == "tiled"), name
        if tiling == "tiled":
            assert render_metrics["tileCount"] > 1
        assert reference_metrics["readbackBytes"] == frame.nbytes, name
        expected_gpu_bytes = height * width * 4 + 4 * max(1, render_metrics["tileCount"])
        assert render_metrics["readbackBytes"] == expected_gpu_bytes, name
        assert (render_metrics["originalAlphaMs"] > 0) == restores_alpha and reference_metrics["originalAlphaMs"] == 0, name
        assert render_metrics["renderSequence"] == 1 and reference_metrics["renderSequence"] == 2, name
    print("GPU BGRA8 matched the scalar reference over eight full/tiled/crop cases, with exact readback size, original alpha and float reuse")


def check_metering_cache(exe, frame, base):
    height, width = 333, 517
    image = frame[np.arange(height)[:, None] % frame.shape[0], np.arange(width) % frame.shape[1]]
    second = image.copy()
    second[..., :3] *= .7
    options = f"{base} --auto-exposure true --auto-exposure-meter center_weighted"
    adobe = f"{options} --input-color adobe_rgb"
    median = f"{adobe} --auto-exposure-meter median"
    for tiling in ("legacy", "tiled"):
        environment = {key: value for key, value in os.environ.items() if not key.upper().startswith("SPEKTRAFILM_")}
        environment["SPEKTRAFILM_VULKAN_TILE_MODE"] = tiling
        cases = (
            (image, options, True, False),
            (image, f"{options} --print-exposure .3", False, True),
            (image, adobe, False, False),
            (image, median, False, False),
            (image, f"{median} --stock fujifilm_provia_100f", False, True),
            (second, median, True, False),
            (second, f"{median} --auto-exposure false", False, False),
            (second, f"{median} --film-exposure .2", False, True),
        )
        request = b"".join(
            (frame_request(source, args) if replace else f"REUSE {args}\n".encode("ascii")) + b"METRICS\n"
            for source, args, replace, _ in cases
        )
        replied = run_stream(exe, request, mode="--native-preview-stream", env=environment)
        assert len(replied) == len(cases) * 2
        for index, (source, args, _, hit) in enumerate(cases):
            fresh, = run_stream(exe, frame_request(source, args), mode="--export-stream", env=environment)
            assert fresh[0] == 0 and fresh == replied[index * 2], (tiling, index, args)
            metrics = json.loads(replied[index * 2 + 1][1])
            assert metrics["tiled"] == (tiling == "tiled")
            assert metrics["meteringCacheHit"] == hit, (tiling, index, metrics)
            ran = not hit and not args.endswith("--auto-exposure false")
            assert (metrics["meteringMs"] > 0) == ran, (tiling, index, metrics)
    print("Metering cache matched sixteen fresh full-frame and tiled renders, including source, input colour and method changes")


def check_print_optics_mode(exe, frame, base):
    small = frame[::3, ::3].copy()
    scanner = base + " --scanner-enabled true --scanner-mtf 15"
    print_optics = (" --print-diffusion-family pro_mist --print-diffusion-strength 1.5"
                    " --scanner-glare .07 --scanner-glare-roughness 1 --scanner-glare-blur .6")
    print_development = (" --print-exposure 1.2 --print-gamma 1.35 --print-push-pull .6"
                         " --print-shadow-shape .2 --print-highlight-shape -.3 --print-bleach-bypass .4"
                         " --cyan-filter 20 --magenta-filter 12 --yellow-filter -17"
                         " --preflash .2 --preflash-magenta 10 --preflash-yellow -8")
    request = b"".join(
        frame_request(small, f"{scanner} --mode {mode}{extra}")
        for mode in ("scan", "scan_inverted", "print")
        for extra in ("", print_optics, print_development, print_optics + print_development)
    )
    for stream in ("--native-preview-stream", "--export-stream"):
        replies = run_stream(exe, request, mode=stream)
        assert len(replies) == 12 and all(status == 0 for status, _ in replies), stream
        assert all(reply == replies[0] for reply in replies[1:4]), (stream, "Scan uses a print-only setting")
        assert all(reply == replies[4] for reply in replies[5:8]), (stream, "Inverted scan uses a print-only setting")
        assert all(reply != replies[8] for reply in replies[9:]), (stream, "Print setting has no effect in Print Simulation")
        print(f"{stream}: print development, diffusion and glare affect Print Simulation and leave both scan encodings byte exact")


def check_optical_prerequisites(exe, frame, base):
    small = frame[::3, ::3].copy()
    cases = [
        ("camera diffusion",
         "--camera-diffusion-family off", "--camera-diffusion-family pro_mist",
         "--camera-diffusion-strength 1.5 --camera-diffusion-warmth 1.1"),
        ("print diffusion",
         "--print-diffusion-family off", "--print-diffusion-family pro_mist",
         "--print-diffusion-strength 1.5 --print-diffusion-warmth 1.1"),
        ("scanner",
         "--scanner-enabled false", "--scanner-enabled true",
         "--scanner-white true --scanner-white-level .7 --scanner-mtf 15"),
        ("scanner white point",
         "--scanner-enabled true --scanner-white false", "--scanner-enabled true --scanner-white true",
         "--scanner-white-level .7"),
        ("scanner black point",
         "--scanner-enabled true --scanner-black false", "--scanner-enabled true --scanner-black true",
         "--scanner-black-level .18"),
        ("automatic exposure",
         "--auto-exposure false", "--auto-exposure true", "--auto-exposure-meter median"),
        ("color adaptation",
         "--color-adaptation false", "--color-adaptation true",
         "--color-input-compression false --color-curve-smoothing false "
         "--color-output-lightness-compression false --color-output-chroma-compression false"),
    ]
    request = b"".join(
        frame_request(small, f"{base} --mode print {parent} {extra}")
        for _, off, on, children in cases for parent in (off, on) for extra in ("", children)
    )
    replies = run_stream(exe, request, mode="--native-preview-stream")
    assert len(replies) == 4 * len(cases) and all(status == 0 for status, _ in replies), "GPU prerequisite sweep"
    for index, (label, _, _, _) in enumerate(cases):
        omitted, staged, active, tuned = replies[4 * index:4 * index + 4]
        assert omitted == staged, (label, "disabled settings changed the output")
        # A particular source may already fit the adapted gamut and density curves.
        if label != "color adaptation":
            assert active != tuned, (label, "enabled settings had no effect")
    print(f"Vulkan output is byte-exact with {len(cases)} dormant option groups omitted")


def check_grain_prerequisites(exe, frame, base):
    small = frame[::16, ::16].copy()
    cases = [
        ("off", "", "--grain-final-blur 0 --grain-amount .5 --grain-seed 455 --grain-synthesis-size 2", ""),
        ("preview", "--grain-sublayers false",
         "--grain-layer-scale-0 9 --grain-microstructure 1 --grain-microstructure-sigma 500 --grain-synthesis-amount 0",
         "--grain-sublayer-count 5 --grain-dye-cloud-blur 3 --grain-amount 1.5"),
        ("production", "--grain-sublayers true",
         "--grain-sublayer-count 8 --grain-synthesis-size 2",
         "--grain-layer-scale-0 9 --grain-particle-area 2"),
        ("production", "--grain-sublayers false",
         "--grain-layer-scale-0 9 --grain-dye-cloud-blur 3 --grain-microstructure 1 --grain-microstructure-sigma 500",
         "--grain-sublayer-count 5 --grain-particle-area 2"),
        ("synthesis", "--grain-sublayers false --grain-synthesis-layered false",
         "--grain-amount .5 --grain-saturation 0 --grain-sublayer-count 8 --grain-uniformity-r .1 "
         "--grain-layer-scale-0 9 --grain-synthesis-layer-scale-0 9 --grain-dye-cloud-blur 3 --grain-particle-area 2 "
         "--grain-microstructure 1 --grain-microstructure-sigma 500",
         "--grain-synthesis-amount 0"),
        ("synthesis", "--grain-sublayers true --grain-synthesis-layered true",
         "--grain-amount .5 --grain-saturation 0 --grain-sublayer-count 8 --grain-uniformity-r .1",
         "--grain-synthesis-layer-scale-0 9 --grain-dye-cloud-blur 4 --grain-particle-area 2"),
    ]
    modes = ("print", "scan", "scan_inverted")
    request = b"".join(
        frame_request(small, f"{base} --mode {mode} --film-format super8 --enlarger-scale 32 "
                      f"--grain-model {model} --grain-synthesis-samples 4 {state} {extra}")
        for mode in modes for model, state, inactive, active in cases
        for extra in ("", inactive, active)
    )
    replies = run_stream(exe, request, mode="--native-preview-stream", timeout=60)
    assert len(replies) == 3 * len(modes) * len(cases), "GPU grain model sweep"
    for mode_index, mode in enumerate(modes):
        for case_index, (model, state, _, active) in enumerate(cases):
            index = 3 * (mode_index * len(cases) + case_index)
            omitted, staged, tuned = replies[index:index + 3]
            assert all(status == 0 and len(payload) == small.nbytes for status, payload in (omitted, staged, tuned)), (mode, model, state)
            assert np.isfinite(np.frombuffer(tuned[1], dtype="<f4")).all(), (mode, model, state, "finite grain output")
            assert omitted == staged, (mode, model, state, "inactive grain settings changed the output")
            if active:
                assert omitted != tuned, (mode, model, state, "active grain settings had no effect")
    print(f"Vulkan grain model and layer prerequisites verified in {len(replies)} renders over Print and both Scan outputs")

    chart = frame[::3, ::3].copy()
    synthesis = (f"{base} --grain-model synthesis --film-format super8 --enlarger-scale 12 "
                 "--grain-final-blur 25 --grain-synthesis-observation 0")
    options = [
        "--grain-synthesis-amount 1 --grain-synthesis-samples 1",
        "--grain-synthesis-amount 1 --grain-synthesis-samples 24 --grain-synthesis-radius-quantile .95",
        "--grain-synthesis-amount 0 --grain-synthesis-samples 24",
        "--grain-synthesis-amount 0 --grain-final-blur 0",
    ]
    env = {**os.environ, "SPEKTRAFILM_VULKAN_GRAIN_DENSITY_CACHE": "0",
           "SPEKTRAFILM_VULKAN_TILE_MODE": "legacy"}
    for stream, mode in (("native-preview", "print"), ("export", "scan_inverted")):
        request = b"".join(frame_request(chart, f"{synthesis} --mode {mode} {extra}") + b"METRICS\n"
                           for extra in options)
        replies = run_stream(exe, request, mode=f"--{stream}-stream", env=env, timeout=30)
        assert len(replies) == 8 and all(status == 0 for status, _ in replies), (stream, mode)
        pixels = [data for _, data in replies[::2]]
        metrics = [json.loads(data) for _, data in replies[1::2]]
        assert all(len(data) == chart.nbytes for data in pixels), (stream, mode)
        assert pixels[0] == pixels[1], (stream, mode, "fixed radius and observation ignore their dormant options")
        assert pixels[1] != pixels[2] != pixels[3], (stream, mode, "synthesis and final blur are independent")
        assert metrics[1]["passCount"] == metrics[2]["passCount"] + 6, (stream, mode, "zero synthesis skips six dispatches")
    print("Vulkan fixed observation and zero-amount Grain Synthesis verified in Viewer and export streams")


def check_negative_density_cache(exe, frame, base):
    height, width = 259, 521
    chart = frame[np.arange(height)[:, None] % frame.shape[0], np.arange(width) % frame.shape[1]]
    changed = chart.copy()
    changed[..., :3] *= .85
    plain = f"{base} --grain-model off"
    optics = (f"{plain} --film-format super8 --halation-amount 1 --scatter-amount .5 --halation-boost 1 "
              "--camera-diffusion-family pro_mist --camera-diffusion-strength 1.5 "
              "--dir-amount 1.5 --dir-diffusion 80 --dir-tail-weight .3")
    printer = "--print-exposure .3 --print-diffusion-family black_pro_mist --print-diffusion-strength 1.5"
    scanner = "--scanner-enabled true --scanner-glare .08 --scanner-mtf 15"
    cases = (
        (chart, plain, False),
        (None, f"{plain} --print-exposure .4", True),
        (None, f"{plain} --negative-bleach-bypass .2", True),
        (None, f"{plain} --film-exposure .2", False),
        (None, f"{plain} --film-exposure .2 --output-color linear_rec709", True),
        (None, f"{plain} --input-color prophoto", False),
        (None, f"{plain} --stock fujifilm_provia_100f", False),
        (None, f"{plain} --uv-enabled true --uv-cutoff 415", False),
        (None, optics, False),
        (None, f"{optics} {printer}", True),
        (None, f"{optics} {printer} {scanner}", True),
        (None, f"{optics} --grain-model preview --grain-amount 1.6", True),
        (None, f"{optics} --grain-model production --grain-amount 1.6", False),
        (None, f"{optics} --grain-model production --grain-amount 2", True),
        (None, f"{optics} --halation-protect 1.3", False),
        (None, f"{optics} --camera-diffusion-warmth .5", False),
        (None, f"{optics} --dir-amount 1.1", False),
        (None, f"{optics} --dir-amount 1.1 --mode scan_inverted {scanner}", True),
        (changed, f"{optics} --dir-amount 1.1 --mode scan_inverted {scanner}", False),
        (None, f"{optics} --dir-amount 1.1 --mode scan_inverted {scanner} --scanner-mtf 25", True),
        (chart[:, :-3].copy(), f"{optics} --dir-amount 1.1 --mode scan_inverted {scanner}", False),
        (None, f"{optics} --dir-amount 1.1 --mode scan_inverted {scanner} --scanner-mtf 25", True),
    )
    packet = b"".join(
        (frame_request(source, options) if source is not None else f"REUSE {options}\n".encode("ascii")) + b"METRICS\n"
        for source, options, _ in cases
    )
    clean = {key: value for key, value in os.environ.items() if not key.upper().startswith("SPEKTRAFILM_")}
    full = {**clean, "SPEKTRAFILM_VULKAN_TILE_MODE": "legacy"}
    tiled = {**clean, "SPEKTRAFILM_VULKAN_TILE_MODE": "tiled", "SPEKTRAFILM_VULKAN_TILE_WIDTH": "512",
             "SPEKTRAFILM_VULKAN_TILE_HEIGHT": "512"}
    for env in (full, tiled):
        disable = {**env, "SPEKTRAFILM_VULKAN_NEGATIVE_DENSITY_CACHE": "0"}
        candidate = run_stream(exe, packet, mode="--native-preview-stream", env=env, timeout=60)
        reference = run_stream(exe, packet, mode="--native-preview-stream", env=disable, timeout=60)
        assert len(candidate) == len(reference) == len(cases) * 2
        for index, (_, options, hit) in enumerate(cases):
            actual, stats = candidate[index * 2:index * 2 + 2]
            expected, clean_stats = reference[index * 2:index * 2 + 2]
            assert actual[0] == 0 and stats[0] == 0 and clean_stats[0] == 0, (options, actual[1][:400])
            assert actual == expected, (index, options, env["SPEKTRAFILM_VULKAN_TILE_MODE"])
            metrics, uncached = json.loads(stats[1]), json.loads(clean_stats[1])
            hit = hit and env is full
            assert metrics["negativeDensityCacheHit"] == hit, (index, options, metrics)
            assert (metrics["passCount"] < uncached["passCount"]) == hit, (index, options)
            assert metrics["transientCachedBytes"] == uncached["transientCachedBytes"], (index, options)
    print(f"Negative density reuse matched {2 * len(cases)} recomputed full/tiled results with unchanged scratch allocations")


def check_production_grain_plan(exe, frame, base, reference=None, validation=False):
    chart = frame[np.arange(193)[:, None] % frame.shape[0], np.arange(1537) % frame.shape[1]].copy()
    chart[..., 3] = np.linspace(0, 1, chart.shape[1], dtype="<f4")
    base += " --film-format 8 --dir-amount 0 --halation-amount 0 --scatter-amount 0 --scanner-enabled false"
    grain = f"{base} --grain-model production --grain-seed 455"
    cases = [
        ("off", f"{base} --grain-model off", 0),
        ("unlayered", f"{grain} --grain-sublayers false --grain-final-blur 0", 3),
        ("unlayered blur", f"{grain} --grain-sublayers false --grain-final-blur 25", 5),
        ("layered", f"{grain} --grain-dye-cloud-blur 0 --grain-microstructure 0 --grain-final-blur 0", 4),
        ("default", grain, 8),
        ("stacked", f"{grain} --grain-particle-area 5 --grain-particle-scale-r 10 --grain-dye-cloud-blur 10"
         " --grain-final-blur 25 --grain-microstructure 4 --grain-microstructure-sigma 500", 10),
    ]
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("SPEKTRAFILM_")}
    env.update(SPEKTRAFILM_VULKAN_GRAIN_DENSITY_CACHE="0", SPEKTRAFILM_VULKAN_NEGATIVE_DENSITY_CACHE="0",
               SPEKTRAFILM_VULKAN_TILE_WIDTH="321", SPEKTRAFILM_VULKAN_TILE_HEIGHT="96")
    for verb in ("FRAME", "FRAME8"):
        packet = b"".join(frame_request(chart, options, verb) + b"METRICS\n" for _, options, _ in cases)
        def run(worker, layout, validate=False):
            replies = run_stream(worker, packet, mode="--native-preview-stream",
                                 env={**env, "SPEKTRAFILM_VULKAN_TILE_MODE": layout}, timeout=80, validation=validate)
            assert len(replies) == len(cases) * 2 and all(status == 0 for status, _ in replies), layout
            return [(pixels, json.loads(stats)) for (_, pixels), (_, stats) in zip(replies[::2], replies[1::2])]

        full = run(exe, "legacy", validation)
        tiled = run(exe, "tiled", validation)
        prior = run(reference, "legacy") if reference else None
        for i, (name, _, passes) in enumerate(cases):
            pixels, metrics = full[i]
            split, tile_metrics = tiled[i]
            assert metrics["passCount"] - full[0][1]["passCount"] == passes, (name, metrics)
            grain_bytes = (0, 68, 68, 84, 120, 136)[i] * chart.shape[0] * chart.shape[1]
            assert metrics["estimatedFullFrameGpuBytes"] - full[0][1]["estimatedFullFrameGpuBytes"] == grain_bytes, name
            assert tile_metrics["tiled"] and tile_metrics["tileCount"] > 1, name
            if prior:
                assert pixels == prior[i][0], (name, verb, "full-frame output changed")
                if name == "unlayered":
                    saved = prior[i][1]["transientCachedBytes"] - metrics["transientCachedBytes"]
                    assert saved >= grain_bytes, (name, saved, grain_bytes)
                    print(f"{verb} unlayered GPU scratch saved: {saved} bytes")
            if verb == "FRAME":
                a = np.frombuffer(pixels, "<f4").reshape(chart.shape)
                b = np.frombuffer(split, "<f4").reshape(chart.shape)
                np.testing.assert_array_equal(b[..., 3], chart[..., 3])
                np.testing.assert_allclose(b[..., :3], a[..., :3], rtol=0, atol=2e-6, err_msg=name)
            else:
                assert pixels == split, (name, "packed tile seam")
            if name == "unlayered":
                assert tile_metrics["tileOverlap"] == 0
            if name == "stacked":
                assert tile_metrics["tileOverlap"] > 64
            print(f"{verb} {name}: {passes} grain passes, {tile_metrics['tileOverlap']} px tile overlap")


def check_grain_density_cache(exe, frame, base):
    chart = frame[np.arange(251)[:, None] % frame.shape[0], np.arange(387) % frame.shape[1]]
    chart[..., 3] = np.linspace(0, 1, chart.shape[1], dtype=np.float32)
    changed = chart.copy()
    changed[..., :3] *= .65
    production = f"{base} --film-format super8 --grain-model production --grain-amount 1.4"
    print_diffusion = "--print-diffusion-family black_pro_mist --print-diffusion-strength 1.4"
    scanner = "--scanner-enabled true --scanner-glare .08 --scanner-mtf 15"
    preview = f"{base} --grain-model preview --grain-amount 1.5"
    synthesis = (f"{base} --film-format super8 --grain-model synthesis --grain-synthesis-samples 4 "
                 "--grain-synthesis-layered true")
    cases = (
        (chart, production, 0),
        (None, f"{production} --print-exposure .45", 8),
        (None, f"{production} --print-gamma 1.3 {print_diffusion}", 8),
        (None, f"{production} {print_diffusion} {scanner}", 8),
        (None, f"{production} --mode scan_inverted {scanner}", 8),
        (None, f"{production} --grain-seed 391", 0),
        (None, f"{production} --grain-seed 391 --print-exposure .6", 8),
        (None, f"{production} --grain-sublayers false --grain-final-blur 1.2", 0),
        (None, f"{production} --film-format 35", 0),
        (None, f"{production} --film-exposure .2", 0),
        (None, f"{production} --stock fujifilm_provia_100f", 0),
        (None, f"{production} --input-color prophoto", 0),
        (None, f"{production} --paper kodak_2383", 0),
        (changed, production, 0),
        (None, f"{production} --print-exposure .4", 8),
        (changed[:, :-13].copy(), production, 0),
        (None, f"{production} --print-exposure .45", 8),
        (None, f"{base} --grain-model off", 0),
        (None, preview, 0),
        (None, f"{preview} --print-exposure -.4", 1),
        (None, f"{preview} --grain-amount .7", 0),
    )
    synthesis_cases = (
        (chart[::3, ::3].copy(), synthesis, 0),
        (None, f"{synthesis} --print-exposure -.4", 10),
        (None, f"{synthesis} --grain-synthesis-size 1.3", 0),
        (None, f"{synthesis} --grain-synthesis-size 1.3 {scanner}", 10),
    )

    clean = {k: v for k, v in os.environ.items() if not k.upper().startswith("SPEKTRAFILM_")}
    for tiled, packed in ((False, False), (False, True), (True, True)):
        env = {**clean, "SPEKTRAFILM_VULKAN_TILE_MODE": "tiled" if tiled else "legacy",
               "SPEKTRAFILM_VULKAN_TILE_WIDTH": "192", "SPEKTRAFILM_VULKAN_TILE_HEIGHT": "128"}
        no_cache = {**env, "SPEKTRAFILM_VULKAN_GRAIN_DENSITY_CACHE": "0"}
        matrix = cases if tiled else cases + synthesis_cases
        frame_verb, reuse_verb = ("FRAME8", "REUSE8") if packed else ("FRAME", "REUSE")
        packet = b"".join(
            (frame_request(src, opts, frame_verb) if src is not None else f"{reuse_verb} {opts}\n".encode("ascii"))
            + b"METRICS\n" for src, opts, _ in matrix
        )
        active = run_stream(exe, packet, mode="--native-preview-stream", env=env, timeout=60)
        clean_frames = run_stream(exe, packet, mode="--native-preview-stream", env=no_cache, timeout=60)
        assert len(active) == len(clean_frames) == len(matrix) * 2
        for index, (_, opts, saved_passes) in enumerate(matrix):
            pixels, stats = active[2 * index:2 * index + 2]
            reference, reference_stats = clean_frames[2 * index:2 * index + 2]
            assert pixels[0] == stats[0] == reference_stats[0] == 0, (index, opts, pixels[1][:400])
            assert pixels == reference, (index, opts, "grain cache changed returned pixels")
            actual, expected = json.loads(stats[1]), json.loads(reference_stats[1])
            skips = 0 if tiled else saved_passes
            assert actual["grainDensityCacheHit"] == bool(skips), (index, opts, actual)
            assert expected["grainDensityCacheHit"] is False
            assert expected["passCount"] - actual["passCount"] == skips, (index, opts, actual, expected)
            assert actual["transientCachedBytes"] == expected["transientCachedBytes"], (index, opts)
        print(f"Grain cache: {len(matrix)} exact {'packed' if packed else 'float'} replies "
              f"with {'tiled' if tiled else 'full-frame'} development and unchanged scratch bytes")


def check_scanner_cache(exe, frame, base, validation=False):
    chart = frame[np.arange(251)[:, None] % frame.shape[0], np.arange(387) % frame.shape[1]]
    chart[..., 3] = np.linspace(0, 1, chart.shape[1], dtype=np.float32)
    changed = chart.copy()
    changed[..., :3] *= .7
    optics = (f"{base} --film-format super8 --grain-model production --grain-amount 1.4 "
              "--print-diffusion-family black_pro_mist --print-diffusion-strength 1.5 "
              "--halation-amount .6 --dir-amount 1.3 --color-adaptation true")
    sharpen = "--scanner-enabled true --scanner-unsharp-radius 90 --scanner-unsharp-amount .8"
    post = f"{sharpen} --scanner-glare .08 --scanner-glare-blur 3 --scanner-mtf 40"
    stacked = f"{optics} {post}"
    radius = f"{stacked} --scanner-unsharp-radius 55"
    scan = f"{base} --mode scan_inverted --grain-model off {sharpen} --scanner-mtf 40"
    mtf = (f"{base} --grain-model off --halation-amount 0 --scatter-amount 0 "
           "--scanner-enabled true --scanner-glare 0 --scanner-unsharp-amount 0 --scanner-mtf 40")
    cases = (
        (chart, stacked, False, False, False),
        (None, f"{stacked} --scanner-unsharp-amount 1.4", True, True, True),
        (None, radius, True, False, True),
        (None, f"{radius} --color-output-chroma-compression false", True, True, True),
        (None, f"{radius} --scanner-unsharp-amount 0", True, False, True),
        (None, f"{radius} --scanner-unsharp-amount 1.2", True, True, True),
        (None, f"{radius} --scanner-mtf 70", False, False, True),
        (None, f"{radius} --scanner-glare .11", False, False, True),
        (None, f"{radius} --scanner-glare-blur 0 --scanner-glare-roughness .5", False, False, True),
        (None, f"{radius} --scanner-white true --scanner-white-level .8", False, False, False),
        (None, f"{radius} --print-exposure .2", False, False, False),
        (None, f"{radius} --print-diffusion-strength .6", False, False, False),
        (None, f"{radius} --grain-seed 391", False, False, False),
        (None, f"{radius} --output-color linear_rec709", False, False, False),
        (None, f"{radius} --paper kodak_2383", False, False, False),
        (None, f"{radius} --input-color prophoto", False, False, False),
        (None, f"{radius} --stock fujifilm_provia_100f", False, False, False),
        (changed, stacked, False, False, False),
        (None, f"{stacked} --scanner-unsharp-amount 1.4", True, True, True),
        (changed[:, :-13].copy(), stacked, False, False, False),
        (None, f"{stacked} --scanner-unsharp-amount 2.0", True, True, True),
        (None, scan, False, False, False),
        (None, f"{scan} --scanner-unsharp-amount 1.2", True, True, None),
        (None, f"{base} --grain-model off {sharpen} --scanner-glare .11", False, False, False),
        (None, f"{base} --grain-model off {sharpen} --scanner-glare .11 --scanner-unsharp-amount 1.4", True, True, True),
        (None, f"{base} --grain-model off {sharpen}", False, False, True),
        (None, f"{base} --grain-model off {sharpen} --scanner-unsharp-amount 1.4", True, True, True),
        (None, f"{base} --grain-model off", False, False, False),
        (None, f"{base} --grain-model off {sharpen}", False, False, False),
        (chart, mtf, False, False, False),
        (None, f"{mtf} --scanner-mtf 60", False, False, True),
        (None, f"{mtf} --scanner-unsharp-radius 90 --scanner-unsharp-amount .5", False, False, False),
        (None, f"{mtf} --scanner-unsharp-radius 90 --scanner-unsharp-amount 1.4", True, True, False),
    )
    clean = {key: value for key, value in os.environ.items() if not key.upper().startswith("SPEKTRAFILM_")}
    for tiled, packed in ((False, False), (False, True), (True, True)):
        env = {**clean, "SPEKTRAFILM_VULKAN_TILE_MODE": "tiled" if tiled else "legacy",
               "SPEKTRAFILM_VULKAN_TILE_WIDTH": "192", "SPEKTRAFILM_VULKAN_TILE_HEIGHT": "128"}
        forced = {**env, "SPEKTRAFILM_VULKAN_SCANNER_CACHE": "0"}
        # Packed Viewer requests require sRGB. The float route covers output-space invalidation.
        matrix = [case for case in cases if not packed or "--output-color linear_rec709" not in case[1]]
        frame_verb, reuse_verb = ("FRAME8", "REUSE8") if packed else ("FRAME", "REUSE")
        packet = b"".join(
            (frame_request(src, options, frame_verb) if src is not None else f"{reuse_verb} {options}\n".encode("ascii"))
            + b"METRICS\n" for src, options, _, _, _ in matrix
        )
        active = run_stream(exe, packet, mode="--native-preview-stream", env=env, timeout=80, validation=validation)
        reference = run_stream(exe, packet, mode="--native-preview-stream", env=forced, timeout=80, validation=validation)
        assert len(active) == len(reference) == len(matrix) * 2
        for index, (_, options, base_hit, blur_hit, print_hit) in enumerate(matrix):
            pixels, metrics = active[2 * index:2 * index + 2]
            expected, full_metrics = reference[2 * index:2 * index + 2]
            assert pixels[0] == metrics[0] == full_metrics[0] == 0, (index, options, pixels[1][:400])
            assert pixels == expected, (index, options, "scanner checkpoint changed pixels")
            stats, uncached = json.loads(metrics[1]), json.loads(full_metrics[1])
            assert stats["scannerBaseCacheHit"] == (base_hit and not tiled), (index, options, stats)
            assert stats["scannerUnsharpCacheHit"] == (blur_hit and not tiled), (index, options, stats)
            if tiled or print_hit is not None:
                assert stats["postPrintCacheHit"] == (not tiled and print_hit), (index, options, stats)
            assert not (uncached["scannerBaseCacheHit"] or uncached["scannerUnsharpCacheHit"] or uncached["postPrintCacheHit"])
            assert stats["transientCachedBytes"] == uncached["transientCachedBytes"], (index, options)
            saved = uncached["passCount"] - stats["passCount"]
            assert saved >= 2 + 2 * blur_hit if not tiled and (base_hit or print_hit) else saved == 0, (index, options, saved)
        print(f"Scanner cache: {len(matrix)} exact {'packed' if packed else 'float'} replies "
              f"with {'tiled' if tiled else 'full-frame'} development and unchanged scratch bytes")


def wide_blur_chart():
    chart = np.full((97, 4609, 4), .22, dtype="<f4")
    chart[:, :10, :3] = .5
    chart[12:54, 750:892, :3] = (.42, .31, .55)
    chart[24:77, 2311:2319, :3] = (.58, .4, .36)
    chart[..., 3] = np.linspace(.03, .96, chart.shape[1], dtype=np.float32)
    return chart


def check_wide_scanner(exe, base):
    opts = (f"{base} --film-format 8 --grain-model off --halation-amount 0 --scatter-amount 0 "
            "--output-color linear_rec709 --scanner-enabled true --scanner-glare .02 --scanner-mtf 75 "
            "--scanner-unsharp-radius 100 --scanner-unsharp-amount 1.2")
    wide = f"{opts} --scanner-unsharp-physical true"
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("SPEKTRAFILM_")}
    legacy = {**env, "SPEKTRAFILM_VULKAN_TILE_MODE": "legacy"}
    tiled = {**env, "SPEKTRAFILM_VULKAN_TILE_MODE": "tiled",
             "SPEKTRAFILM_VULKAN_TILE_WIDTH": "767", "SPEKTRAFILM_VULKAN_TILE_HEIGHT": "383"}
    chart = wide_blur_chart()
    mode = "--native-preview-stream"
    for src in (chart, np.ascontiguousarray(chart.transpose(1, 0, 2))):
        packet = frame_request(src, wide) + b"METRICS\n"
        a, stats = run_stream(exe, packet, mode=mode, env=legacy, timeout=60)
        b, tiled_stats = run_stream(exe, packet, mode=mode, env=tiled, timeout=60)
        assert a[0] == b[0] == stats[0] == tiled_stats[0] == 0, (a[1][:300], b[1][:300])
        full = np.frombuffer(a[1], "<f4").reshape(src.shape)
        split = np.frombuffer(b[1], "<f4").reshape(src.shape)
        error = float(np.max(np.abs(full[..., :3] - split[..., :3])))
        assert error <= 2e-6, (src.shape, error)
        assert np.array_equal(full[..., 3], src[..., 3]) and np.array_equal(split[..., 3], src[..., 3])
        assert json.loads(stats[1])["scannerUnsharpReduction"] == json.loads(tiled_stats[1])["scannerUnsharpReduction"] == 2
        print(f"Wide scanner radius: {src.shape[1]}x{src.shape[0]} full/tiled maximum RGB error {error:.3g}, exact alpha")
    packet = frame_request(chart, opts) + b"METRICS\n" + b"".join(
        f"REUSE {recipe}\nMETRICS\n".encode("ascii") for recipe in
        (wide, f"{wide} --scanner-unsharp-amount .65", opts))
    sequence = run_stream(exe, packet, mode=mode, env=legacy, timeout=60)
    assert len(sequence) == 8 and all(row[0] == 0 for row in sequence)
    assert sequence[0] != sequence[2] and sequence[0] == sequence[6]
    metrics = [json.loads(row[1]) for row in sequence[1::2]]
    assert [row["scannerUnsharpReduction"] for row in metrics] == [1, 2, 2, 1]
    assert [row["scannerUnsharpCacheHit"] for row in metrics] == [False, False, True, False]
    assert len({row["transientCachedBytes"] for row in metrics}) == 1
    print("Wide scanner radius: exact legacy restore, saved wide blur and unchanged scratch size")


def check_wide_dir(exe, base):
    opts = (f"{base} --mode scan --film-format 8 --grain-model off --halation-amount 0 --scatter-amount 0 "
            "--output-color linear_rec709 --dir-amount 1 --dir-diffusion 100 --dir-tail-size 135 --dir-tail-weight .75")
    wide = f"{opts} --dir-physical true"
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith("SPEKTRAFILM_")}
    legacy = {**env, "SPEKTRAFILM_VULKAN_TILE_MODE": "legacy"}
    tiled = {**env, "SPEKTRAFILM_VULKAN_TILE_MODE": "tiled"}
    chart = wide_blur_chart()
    mode = "--native-preview-stream"
    for src in (chart, np.ascontiguousarray(chart.transpose(1, 0, 2))):
        packet = frame_request(src, wide) + b"METRICS\n"
        a, full_metrics = run_stream(exe, packet, mode=mode, env=legacy)
        b, tiled_metrics = run_stream(exe, packet, mode=mode, env=tiled)
        assert all(status == 0 for status, _ in (a, b, full_metrics, tiled_metrics))
        stats = json.loads(tiled_metrics[1])
        assert not json.loads(full_metrics[1])["tiled"] and stats["tiled"] and stats["tileCount"] > 1, stats
        full = np.frombuffer(a[1], "<f4").reshape(src.shape)
        split = np.frombuffer(b[1], "<f4").reshape(src.shape)
        error = float(np.max(np.abs(full[..., :3] - split[..., :3])))
        assert error <= 2e-6, (src.shape, error)
        np.testing.assert_array_equal(full[..., 3], src[..., 3])
        np.testing.assert_array_equal(split[..., 3], src[..., 3])
        print(f"Wide DIR: {src.shape[1]}x{src.shape[0]} {stats['tileCount']} tiles, maximum RGB error {error:.3g}, exact alpha")

    packet = frame_request(chart, opts) + b"METRICS\n" + b"".join(
        f"REUSE {args}\nMETRICS\n".encode("ascii") for args in (wide, f"{wide} --negative-bleach-bypass .2", opts))
    sequence = run_stream(exe, packet, mode=mode, env=legacy)
    assert len(sequence) == 8 and all(row[0] == 0 for row in sequence)
    assert sequence[0] != sequence[2] and sequence[2] != sequence[4] and sequence[0] == sequence[6]
    metrics = [json.loads(row[1]) for row in sequence[1::2]]
    cache_hits = [row["negativeDensityCacheHit"] for row in metrics]
    assert cache_hits == [False, False, True, False], cache_hits
    assert len({row["transientCachedBytes"] for row in metrics}) == 1
    print("Wide DIR: exact legacy restore, warm wide density reuse and unchanged scratch bytes")


def check_tiled_halation_peak_cache(exe, frame, base):
    # A bright, asymmetric highlight crosses a tile boundary and makes the
    # global peak and the automatic exposure correction independently visible.
    chart = frame[np.arange(256)[:, None] % frame.shape[0], np.arange(384) % frame.shape[1]]
    center_y, center_x = (edge // 2 for edge in chart.shape[:2])
    chart[center_y - 5:center_y + 7, center_x - 8:center_x + 6, :3] *= 4
    changed = chart.copy()
    changed[..., :3] *= .6
    boost = f"{base} --spectral-method hanatos2025 --grain-model off --halation-amount 1 --halation-boost 2"
    exposed = f"{boost} --film-exposure .5"
    metered = f"{boost} --auto-exposure true --auto-exposure-meter median"
    uv = f"{boost} --uv-enabled true --uv-cutoff 415"
    ir = f"{uv} --ir-enabled true --ir-cutoff 640"
    enlarged = f"{boost} --enlarger-scale 1.4 --enlarger-x 4"
    cases = (
        (chart, boost, False),
        (None, f"{boost} --print-exposure .5", True),
        (None, f"{boost} --halation-boost 3 --halation-boost-range .4 --halation-protect 1", True),
        (None, f"{boost} --paper kodak_2383", True),
        (None, f"{boost} --scanner-enabled true --scanner-mtf 15", True),
        (None, f"{boost} --film-gamma 1.3 --film-push-pull .4 --mode scan", True),
        (None, exposed, False),
        (None, f"{exposed} --print-exposure .3", True),
        (None, metered, False),
        (None, f"{metered} --print-exposure .2", True),
        (None, uv, False),
        (None, ir, False),
        (None, f"{ir} --print-exposure .4", True),
        (None, f"{boost} --stock kodak_ektar_100", False),
        (None, f"{boost} --stock kodak_ektar_100 --input-color prophoto", False),
        (None, f"{boost} --stock kodak_ektar_100 --input-color prophoto --spectral-method hanatos2026", False),
        (None, f"{boost} --stock kodak_ektar_100 --input-color prophoto --spectral-method hanatos2026 --color-adaptation true", False),
        (changed, boost, False),
        (None, f"{boost} --print-exposure .7", True),
        (None, enlarged, False),
        (None, f"{enlarged} --print-exposure .6", True),
        (None, boost, False),
        (chart[:, :-3].copy(), boost, False),
        (None, f"{boost} --print-exposure .8", True),
    )
    clean = {key: value for key, value in os.environ.items()
             if not key.upper().startswith("SPEKTRAFILM_") and key.upper() != "DOTNET_STARTUP_HOOKS"}
    tiled = {**clean, "SPEKTRAFILM_VULKAN_TILE_MODE": "tiled", "SPEKTRAFILM_VULKAN_TILE_WIDTH": "192",
             "SPEKTRAFILM_VULKAN_TILE_HEIGHT": "128"}
    disabled = {**tiled, "SPEKTRAFILM_VULKAN_TILED_HALATION_PEAK_CACHE": "0"}
    for stream, frame_verb, reuse_verb in (
        ("--native-preview-stream", "FRAME8", "REUSE8"), ("--export-stream", "FRAME", "REUSE"),
    ):
        packet = b"".join(
            (frame_request(source, options, frame_verb) if source is not None
             else f"{reuse_verb} {options}\n".encode("ascii")) + b"METRICS\n"
            for source, options, _ in cases
        )
        candidate = run_stream(exe, packet, mode=stream, env=tiled, timeout=60)
        reference = run_stream(exe, packet, mode=stream, env=disabled, timeout=60)
        assert len(candidate) == len(reference) == len(cases) * 2, stream
        for index, (_, options, hit) in enumerate(cases):
            actual, stats = candidate[index * 2:index * 2 + 2]
            expected, clean_stats = reference[index * 2:index * 2 + 2]
            assert actual[0] == stats[0] == clean_stats[0] == 0, (stream, options, actual[1][:300])
            assert actual == expected, (stream, index, options)
            metrics, recomputed = json.loads(stats[1]), json.loads(clean_stats[1])
            assert metrics["tileCount"] > 1 and recomputed["tileCount"] == metrics["tileCount"], (stream, index)
            # Export uploads an independently resampled enlargement each request.
            expected_hit = hit and not (frame_verb == "FRAME" and " --enlarger-scale " in options)
            assert metrics["tiledHalationPeakCacheHit"] == expected_hit, (stream, index, options)
            assert not recomputed["tiledHalationPeakCacheHit"], (stream, index)
            assert metrics["uploadBytes"] == recomputed["uploadBytes"], (stream, index)
            if frame_verb == "FRAME":
                assert metrics["uploadBytes"] > 0, (stream, index)
            assert metrics["transientCachedBytes"] <= recomputed["transientCachedBytes"], (stream, index)
        assert candidate[0] != candidate[4], (stream, "changing the boost curve must affect output")
    print(f"Tiled halation peak matches {2 * len(cases)} clean Viewer/export frames with bounded scratch")


def check_tiled_parity(exe, base):
    """Compare genuine multi-tile renders on a signal that crosses tile boundaries."""
    height, width = 769, 1027
    y, x = np.mgrid[0:1:height * 1j, 0:1:width * 1j].astype(np.float32)
    checker = (np.floor(x * 7) + np.floor(y * 9)) % 2
    chart = np.stack((.1 + .7 * x, .07 + .8 * y, .1 + .5 * checker, .15 + .85 * x), axis=-1)
    chart[240:285, 475:530, :3] = 1.5  # Highlight crosses both default tile boundaries.
    # A long, thin image makes both physical scanner kernels wide without
    # requiring a full-size image. The hard RGB and alpha edges cross tiles.
    y, x = np.mgrid[:33, :4097]
    scanner_chart = np.stack((
        np.where((x % 511) < 230, .18, .87),
        np.where(((x + 112) % 727) < 340, .12, .83),
        np.where(((x + y * 2) % 321) < 115, .07, .70),
        np.where((x % 329) < 198, .1, 1.0),
    ), axis=-1).astype(np.float32)
    # The long Super 8 edge exercises the composed scatter and bounce support
    # at large-image sampling while the narrow dimension keeps the probe small.
    y, x = np.mgrid[:31, :12501]
    halation_chart = np.stack((
        np.where(x % 719 < 290, .05, .85),
        np.where((x + y) % 611 < 260, .09, .91),
        np.where(x % 513 < 142, .06, .75),
        .15 + .82 * x / 12501,
    ), axis=-1).astype(np.float32)
    cases = {
        "color": "--grain-model off",
        "8 mm halation/scatter": "--grain-model off --film-format 8 --halation-amount 1 --scatter-amount 0.5",
        "35 mm diffusion": "--grain-model off --film-format 35 --camera-diffusion-family pro_mist "
                           "--camera-diffusion-strength 1.5 --print-diffusion-family black_pro_mist "
                           "--print-diffusion-strength 1.5",
        "70 mm DIR": "--grain-model off --film-format 70 --dir-amount 1.5 --dir-diffusion 80 --dir-tail-weight 0.3",
        "metering/grain/scanner": "--grain-model production --film-format 35 --auto-exposure true --scanner-enabled true",
        "stacked scanner kernels": "--grain-model off --film-format 8 --scanner-enabled true --scanner-mtf 1 "
                                   "--scanner-unsharp-radius 100 --scanner-unsharp-amount 2 --scanner-glare .08 "
                                   "--scanner-glare-roughness 1 --scanner-glare-blur 32",
        "enlarger": "--grain-model off --enlarger-scale 1.3 --enlarger-x 3 --enlarger-y -2",
    }
    clean = {key: value for key, value in os.environ.items()
             if not key.upper().startswith("SPEKTRAFILM_") and key.upper() != "DOTNET_STARTUP_HOOKS"}
    graphs = [(label, options, scanner_chart if label == "stacked scanner kernels" else chart)
              for label, options in cases.items()]
    graphs.append(("stacked scanner kernels, full-width tiles", cases["stacked scanner kernels"],
                   np.ascontiguousarray(scanner_chart.transpose(1, 0, 2))))
    graphs.append(("long Super 8 scatter and bounce", cases["8 mm halation/scatter"], halation_chart))
    for label, options, frame in graphs:
        pictures = []
        for mode in ("legacy", "tiled"):
            environment = {**clean, "SPEKTRAFILM_VULKAN_TILE_MODE": mode}
            request = frame_request(frame, f"{base} {options}") + b"METRICS\nQUIT\n"
            replies = run_stream(exe, request, mode="--export-stream", env=environment)
            assert len(replies) == 3 and all(status == 0 for status, _ in replies), label
            assert len(replies[0][1]) == frame.nbytes
            picture = np.frombuffer(replies[0][1], dtype="<f4").reshape(frame.shape)
            assert np.isfinite(picture).all(), label
            alpha = reference_crop(frame, 1.3, .03, -.02)[..., 3] if label == "enlarger" else frame[..., 3]
            np.testing.assert_allclose(picture[..., 3], alpha, rtol=0, atol=4e-7, err_msg=f"Alpha: {label}")
            if label.startswith("stacked scanner kernels"):
                np.testing.assert_array_equal(picture[..., 3], alpha)
            metrics = json.loads(replies[1][1])
            assert metrics["tiled"] == (mode == "tiled"), (label, mode, metrics)
            assert metrics["readbackBytes"] == frame.nbytes, (label, mode, metrics)
            if mode == "tiled":
                assert metrics["tileCount"] > 1, (label, metrics)
            pictures.append(picture)
        np.testing.assert_allclose(pictures[0], pictures[1], rtol=0, atol=2e-6, err_msg=f"Tile parity: {label}")
        print(f"Tile parity {label}: max code difference {np.max(np.abs(pictures[0] - pictures[1])):.8g}, "
              f"{frame.nbytes} readback bytes")


def check_optical_scratch_lifetime(exe, base):
    frame = source_frame(None)[::2, ::2].copy()
    base += " --grain-model off --film-format 35"
    halation = "--halation-amount 1 --halation-boost 1 --scatter-amount 0.5"
    no_halation = "--halation-amount 0 --scatter-amount 0"
    camera = "--camera-diffusion-family pro_mist --camera-diffusion-strength 1.5"
    print_diffusion = "--print-diffusion-family black_pro_mist --print-diffusion-strength 1.5"
    dir_blur = "--dir-amount 1.5 --dir-diffusion 80 --dir-tail-weight 0.3"
    scanner = "--scanner-enabled true --scanner-glare 0.08 --scanner-unsharp-radius 100 --scanner-unsharp-amount 2"
    graphs = [f"{base} {settings}" for settings in (
        f"{halation} {camera} {dir_blur} {print_diffusion} {scanner} --preflash 0.3",
        f"{no_halation} {camera}",
        f"{no_halation} {dir_blur} {scanner}",
        halation,
        no_halation,
        f"{no_halation} {print_diffusion}",
    )]
    env = {key: value for key, value in os.environ.items()
           if not key.upper().startswith("SPEKTRAFILM_") and key.upper() != "DOTNET_STARTUP_HOOKS"}
    env.update(SPEKTRAFILM_VULKAN_TILE_MODE="tiled", SPEKTRAFILM_VULKAN_TILE_WIDTH="128",
               SPEKTRAFILM_VULKAN_TILE_HEIGHT="64")
    fresh = [run_stream(exe, frame_request(frame, graph), mode="--export-stream", env=env)[0] for graph in graphs]
    assert all(status == 0 and len(output) == frame.nbytes for status, output in fresh)
    assert len({output for _, output in fresh}) == len(graphs), "Each optical fixture must change the image"
    sequence = (0, 1, 5, 3, 2, 4, 5, 1, 2, 0)
    replacement = frame.copy()
    replacement[..., :3] *= .7
    replacement_fresh, = run_stream(exe, frame_request(replacement, graphs[0]), mode="--export-stream", env=env)
    assert replacement_fresh[0] == 0 and replacement_fresh != fresh[0]
    edited = f"{graphs[0]} --film-exposure 0.2"
    edited_fresh, = run_stream(exe, frame_request(replacement, edited), mode="--export-stream", env=env)
    assert edited_fresh[0] == 0 and edited_fresh != replacement_fresh
    request = frame_request(frame, graphs[sequence[0]]) + b"METRICS\n"
    request += b"".join(f"REUSE {graphs[index]}\nMETRICS\n".encode("ascii") for index in sequence[1:])
    request += frame_request(replacement, graphs[0]) + f"METRICS\nREUSE {edited}\nMETRICS\n".encode("ascii")
    reused = run_stream(exe, request, mode="--native-preview-stream", env=env)
    assert reused[::2] == [fresh[index] for index in sequence] + [replacement_fresh, edited_fresh], \
        "Changing optical passes or replacing the source reused stale pixels"
    previous_transient = 0
    for index, (status, payload) in enumerate(reused[1::2]):
        metrics = json.loads(payload)
        assert status == 0 and metrics["tiled"] and metrics["renderSequence"] == index + 1, (index, metrics)
        reclaimable = metrics["reclaimableDeviceHeapBytes"]
        assert 0 <= reclaimable <= previous_transient and (metrics["dynamicGpuBudget"] or reclaimable == 0), metrics
        previous_transient = metrics["transientCachedBytes"]
        if index in (0, len(sequence)):
            assert metrics["uploadBytes"] >= frame.nbytes, metrics
        else:
            assert metrics["uploadBytes"] < frame.nbytes, metrics
    print("Warmed optical graphs match fresh images, with one upload per source even with tiled halation boost")


def check_gpu_budget(exe, base):
    environment = {key: value for key, value in os.environ.items()
                   if not key.upper().startswith("SPEKTRAFILM_") and key.upper() != "DOTNET_STARTUP_HOOKS"}
    pressure = {**environment, "SPEKTRAFILM_VULKAN_TRANSIENT_BUDGET_MB": "128"}
    frame = np.tile(source_frame(None), (4, 3, 1))[:769, :1027].copy()
    large = np.tile(source_frame(None), (5, 5, 1))[:1200, :1800].copy()
    options = f"{base} --grain-model off"
    request = frame_request(frame, options) + b"METRICS\n"
    reference = run_stream(exe, request, mode="--export-stream", env=environment)
    assert all(status == 0 for status, _ in reference)
    original = np.frombuffer(reference[0][1], dtype="<f4")

    request += (
        frame_request(frame, f"{base} --grain-model synthesis --grain-synthesis-samples 2")
        + frame_request(large, options)
        + f"REUSE {options}\nMETRICS\nQUIT\n".encode("ascii")
    )
    replies = run_stream(exe, request, mode="--export-stream", env=pressure)
    assert [status for status, _ in replies] == [0, 0, 1, 1, 0, 0, 0], [status for status, _ in replies]
    metrics = json.loads(replies[1][1])
    assert metrics["tiled"] and metrics["tileCount"] > 1 and metrics["budgetSelectedTiling"]
    assert metrics["estimatedFullFrameGpuBytes"] > metrics["gpuMemoryBudgetBytes"] > 0
    assert b"Grain Synthesis needs more GPU memory" in replies[2][1]
    assert b"more GPU memory for the source buffers" in replies[3][1]
    assert len(replies[0][1]) == frame.nbytes == len(replies[4][1])
    np.testing.assert_allclose(np.frombuffer(replies[0][1], dtype="<f4"), original, rtol=0, atol=2e-6)
    assert replies[0][1] == replies[4][1], "memory rejection must preserve the previously accepted source"
    assert json.loads(replies[5][1])["renderSequence"] == 2
    print(f"GPU memory guard: simulated 128 MiB cap selected {metrics['tileCount']} tiles, "
          "preserved requested size, and recovered after two refused renders.")

    paired = np.tile(source_frame(None), (5, 6, 1))[:1025, :2048].copy()
    scaled = f"{options} --enlarger-scale 1.25 --enlarger-x 3"
    request = frame_request(paired, scaled) + f"METRICS\nREUSE {options}\nMETRICS\nREUSE {scaled}\nMETRICS\n".encode("ascii")
    pressure = {**environment, "SPEKTRAFILM_VULKAN_TRANSIENT_BUDGET_MB": "160"}
    toggled = run_stream(exe, request, mode="--native-preview-stream", env=pressure)
    assert len(toggled) == 6 and all(status == 0 for status, _ in toggled)
    assert toggled[0] == toggled[4] and toggled[2] != toggled[4]
    for _, payload in toggled[3::2]:
        metrics = json.loads(payload)
        assert metrics["alternateSourceCachedBytes"] == 0 and metrics["uploadBytes"] >= paired.nbytes, metrics
    assert metrics["enlargerCacheHit"] and metrics["enlargerMs"] == 0, metrics
    print("GPU memory guard: a 160 MiB budget reuploads the same CPU-cached enlargement without retaining a second GPU source")


def check_adaptive_viewer(exe):
    # Trigger natural tiling above 32 MP with cuts, edges and varying alpha.
    width, height = 8191, 4103
    x = np.arange(width, dtype=np.int32)[None, :]
    y = np.arange(height, dtype=np.int32)[:, None]
    frame = np.empty((height, width, 4), dtype="<f4")
    frame[..., 0] = np.where(x % 719 < 290, .05, .85)
    frame[..., 1] = np.where((x + y) % 611 < 260, .09, .91)
    frame[..., 2] = np.where((x + 2 * y) % 513 < 142, .06, .75)
    frame[..., 3] = .15 + .82 * x / width
    source = frame.tobytes()
    del frame
    clean = {key: value for key, value in os.environ.items()
             if not key.upper().startswith("SPEKTRAFILM_") and key.upper() != "DOTNET_STARTUP_HOOKS"}
    fixed = {**clean, "SPEKTRAFILM_VULKAN_TILE_WIDTH": "512", "SPEKTRAFILM_VULKAN_TILE_HEIGHT": "256"}
    for input_color in ("srgb", "adobe_rgb", "linear_rec2020"):
        options = (f"--input-color {input_color} --output-color srgb --grain-model off "
                   "--film-format 8 --halation-amount 1 --scatter-amount .5")
        command = f"FRAME8 {width} {height} {options}\n".encode("ascii")
        request = b"".join((command, source, b"METRICS\n"))
        frames = []
        for environment in (fixed, clean):
            replies = run_stream(exe, request, mode="--native-preview-stream", env=environment, timeout=90)
            assert len(replies) == 2 and all(status == 0 for status, _ in replies), input_color
            picture = np.frombuffer(replies[0][1], dtype=np.uint8).reshape(height, width, 4)
            metrics = json.loads(replies[1][1])
            assert metrics["tiled"] and metrics["readbackBytes"] == width * height * 4 + 4 * metrics["tileCount"], input_color
            frames.append((picture, metrics))

        (reference, fixed_metrics), (adaptive, adaptive_metrics) = frames
        assert adaptive_metrics["tileCount"] <= fixed_metrics["tileCount"], input_color
        max_error = 0
        for row in range(0, height, 64):
            first = reference[row:row + 64]
            second = adaptive[row:row + 64]
            np.testing.assert_array_equal(first[..., 3], second[..., 3], err_msg=input_color)
            max_error = max(max_error, int(np.max(np.abs(first[..., :3].astype(np.int16) - second[..., :3]))))
        assert max_error <= 1, (input_color, max_error)
        print(f"Adaptive {input_color}: {fixed_metrics['tileCount']} to {adaptive_metrics['tileCount']} tiles, "
              f"max BGRA error {max_error}, exact alpha")


def check_spectral_stock_matrix(exe):
    root = Path(__file__).resolve().parents[1]
    options = json.loads((root / "stocks.json").read_text(encoding="utf-8"))
    profile_root = root / "upstream-spektrafilm/src/spektrafilm/data/profiles"
    frame = source_frame(None)[::17, ::21].copy()
    stocks = [film["Id"] for film in options["Films"]]
    methods = [method["Id"] for method in options["SpectralMethods"]]
    assert methods[0] == "hanatos2025" and "hanatos2026" in methods
    for stock in stocks:
        profile = json.loads((profile_root / f"{stock}.json").read_text(encoding="utf-8"))
        window = profile["data"].get("hanatos2025_adaptation_window_params")
        assert window and len(window) == 4 and np.isfinite(window).all() and all(value > 0 for value in window), stock

    count = 0
    for space in ("srgb", "adobe_rgb", "prophoto", "linear_rec2020"):
        cases = [(stock, mode, method) for stock in stocks for mode in ("print", "scan") for method in methods]
        request = b"".join(frame_request(frame, f"--stock {stock} --mode {mode} --spectral-method {method} --input-color {space}")
                           for stock, mode, method in cases)
        responses = run_stream(exe, request + b"QUIT\n", mode="--native-preview-stream", timeout=90)
        assert len(responses) == len(cases) + 1 and responses[-1] == (0, b"")
        rendered = {}
        for case, (status, payload) in zip(cases, responses):
            assert status == 0 and len(payload) == frame.nbytes, (space, case, status, payload[:100])
            pixels = np.frombuffer(payload, dtype="<f4").reshape(frame.shape)
            assert np.isfinite(pixels).all(), (space, case)
            np.testing.assert_array_equal(pixels[..., 3], frame[..., 3])
            rendered[case] = pixels
        for stock, mode, method in cases:
            if method != "hanatos2026":
                continue
            delta = np.max(np.abs(rendered[(stock, mode, "hanatos2025")] - rendered[(stock, mode, method)]))
            assert delta > 1e-6, (space, stock, mode, "Hanatos 2026 must produce a distinct result")
        count += len(cases)
        print(f"{space}: {len(cases)} finite stock/mode/method renders with intact alpha.")
    print(f"PASS: {count} Vulkan spectral renders and {len(stocks)} explicit Hanatos 2026 calibrations.")


def check_parameter_description(exe):
    raw = subprocess.check_output([str(exe), "--describe"], timeout=15)
    manifest = json.loads(raw)
    assert manifest["schemaVersion"] == 1 and len(manifest["parameterContract"]) == 64
    assert raw == subprocess.check_output([str(exe), "--describe"], timeout=15), "Manifest bytes changed between runs"
    parameters = manifest["parameters"]
    assert len({parameter["key"] for parameter in parameters}) == len(parameters)
    root = Path(__file__).resolve().parents[1]
    panel = json.loads((root / "stocks.json").read_text(encoding="utf-8"))
    by_key = {parameter["key"]: parameter for parameter in parameters}
    for panel_key, renderer_key in (("Films", "stock"), ("Papers", "paper"), ("SpectralMethods", "spectral-method"), ("Modes", "mode")):
        assert {value["Id"] for value in panel[panel_key]}.issubset(by_key[renderer_key]["choices"]), panel_key
    assert all(film["hanatos2025"] and film["hanatos2026"] for film in manifest["scientific"]["films"])

    frame = source_frame(None)[::64, ::96].copy()
    base = "--stock kodak_portra_400 --paper kodak_portra_endura --grain-model off --grain-synthesis-samples 2"
    cases = []
    for option in parameters:
        key, kind = option["key"], option["kind"]
        if kind in ("number", "integer"):
            minimum, maximum, initial = option["minimum"], option["maximum"], option["default"]
            assert minimum <= initial <= maximum, option
            valid = (minimum, initial, maximum)
            invalid = minimum - 1
        elif kind == "boolean":
            assert isinstance(option["default"], bool), option
            valid = ("true", "false")
            invalid = "unknown"
        else:
            assert kind == "choice" and option["default"] in option["choices"], option
            valid = option["choices"]
            invalid = "unknown"
        for value in dict.fromkeys(valid):
            unavailable = key == "mode" and value == "process_negative" and not manifest["scientific"]["academyPrinterDensity"]
            cases.append((key, value, not unavailable))
        cases.append((key, invalid, False))

    # Exercise dependent options with their render stage active.
    exact_contexts = {
        "auto-exposure-meter": "--auto-exposure true",
        "grain-sublayer-count": "--grain-model production --grain-sublayers false",
        "grain-synthesis-radius-quantile": "--grain-model synthesis --grain-synthesis-radius-sd .1",
        "scanner-white-level": "--scanner-enabled true --scanner-white true",
        "scanner-black-level": "--scanner-enabled true --scanner-black true",
        "uv-cutoff": "--uv-enabled true",
        "ir-cutoff": "--ir-enabled true",
        "enlarger-x": "--enlarger-scale 1.2",
        "enlarger-y": "--enlarger-scale 1.2",
    }
    stage_contexts = (
        ("camera-diffusion-", "--camera-diffusion-family pro_mist"),
        ("print-diffusion-", "--print-diffusion-family pro_mist"),
        ("grain-synthesis-", "--grain-model synthesis"),
        ("grain-", "--grain-model production"),
        ("scanner-", "--scanner-enabled true"),
        ("color-", "--color-adaptation true"),
        ("halation-", "--halation-amount 2"),
        ("scatter-", "--scatter-amount 1"),
        ("dir-", "--dir-amount 1"),
        ("preflash-", "--preflash .2"),
    )
    def prerequisites(key):
        return exact_contexts.get(key) or next((args for prefix, args in stage_contexts if key.startswith(prefix)), "")

    request = b"".join(frame_request(frame, f"{base} {prerequisites(key)} --{key} {value}") for key, value, _ in cases)
    replies = run_stream(exe, request + b"QUIT\n", mode="--native-preview-stream", timeout=120)
    assert len(replies) == len(cases) + 1 and replies[-1] == (0, b"")
    for case, (status, payload) in zip(cases, replies):
        key, value, valid = case
        assert status == (0 if valid else 1), (case, status, payload[:200])
        if valid:
            assert len(payload) == frame.nbytes and np.isfinite(np.frombuffer(payload, dtype="<f4")).all(), case
        if key == "mode" and value == "process_negative" and not valid:
            assert b"Academy Printer Density calibration" in payload
    print(f"PASS: {len(parameters)} compiled parameter descriptions and {len(cases)} renderer range/choice/availability probes.")


def check_regional_viewer(exe, base):
    width, height = 1027, 769
    y, x = np.mgrid[:height, :width]
    opaque = np.stack((.11 + .65 * x / width, .07 + .8 * y / height,
                       .1 + .65 * ((x // 23 + y // 49) % 2), np.ones_like(x)), axis=-1).astype(np.float32)
    opaque[659:690, 852:909, :3] = 2.5  # Outside the first region and visible to whole-frame metering/halation.
    translucent = opaque.copy()
    translucent[..., 3] = np.linspace(.1, 1, width, dtype=np.float32)
    spans = [(237, 173, 103, 94), (980, 734, 47, 35), (0, 0, 1, 1)]
    cases = [
        ("print with metering", translucent, "--auto-exposure true"),
        ("halation boost, diffusion and production grain", opaque,
         "--film-format 8 --halation-amount 2 --halation-boost 1 --scatter-amount .4 "
         "--camera-diffusion-family pro_mist --camera-diffusion-strength 1 --grain-model production"),
        ("inverted scan, DIR and scanner", opaque,
         "--mode scan_inverted --dir-amount 1.5 --dir-diffusion 60 --scanner-enabled true "
         "--scanner-unsharp-amount 2 --scanner-unsharp-radius 40"),
        ("opaque enlarger", opaque, "--enlarger-scale 1.2 --enlarger-x 3 --enlarger-y -1"),
        ("translucent enlarger", translucent, "--enlarger-scale 1.1 --enlarger-x 18 --enlarger-y -3"),
    ]
    env = {name: value for name, value in os.environ.items() if not name.startswith("SPEKTRAFILM_VULKAN_")}
    env.update(SPEKTRAFILM_VULKAN_TILE_MODE="tiled", SPEKTRAFILM_VULKAN_TILE_WIDTH="256",
               SPEKTRAFILM_VULKAN_TILE_HEIGHT="192")
    for name, frame, settings in cases:
        options = f"{base} {settings}"
        commands = [b"REQUEST 1 " + frame_request(frame, options, "FRAME8"), b"REQUEST 2 METRICS\n"]
        number = 3
        for left, top, w, h in spans:
            commands.append(f"REQUEST {number} REGION8 {width} {height} {left} {top} {w} {h} {options}\n".encode())
            commands.append(f"REQUEST {number+1} METRICS\n".encode())
            number += 2
        commands.extend((
            f"REQUEST {number} REGION8 {width} {height} 0 0 1 1 {options}\n".encode(),
            f"REQUEST {number+1} METRICS\n".encode(),
            f"REQUEST {number+2} REGION8 {width} {height} {width-1} 0 2 1 {options}\n".encode(),
            f"REQUEST {number+3} REGION8 {width} {height} 0 0 1 1 {base} --grain-model synthesis\n".encode(),
            f"REQUEST {number+4} REUSE8 {width} {height} {options}\n".encode(),
        ))
        capabilities, replies = run_numbered_preview(exe, b"".join(commands), env=env, timeout=40)
        assert capabilities["packedRegion"] is True and capabilities["packedEnlargerAlpha"] is True
        assert [request for request, _, _ in replies] == list(range(1, number + 5))
        assert replies[0][1] == 0 and replies[1][1] == 0
        original = np.frombuffer(replies[0][2], dtype=np.uint8).reshape(height, width, 4)
        np.testing.assert_array_equal(original[..., 3], np.rint(np.clip(frame[..., 3], 0, 1) * np.float32(255)))
        full = json.loads(replies[1][2])
        previous = full
        for index, (left, top, w, h) in enumerate(spans):
            _, status, payload = replies[index * 2 + 2]
            _, metrics_status, body = replies[index * 2 + 3]
            assert status == 0 and metrics_status == 0, (name, payload[:200], body[:200])
            assert payload == original[top:top+h, left:left+w].tobytes(), (name, left, top, w, h)
            metrics = json.loads(body)
            # Optical per-pass data can still upload while the source stays resident.
            assert metrics["sourceRevision"] == full["sourceRevision"] and metrics["uploadBytes"] < frame.nbytes, (name, metrics)
            assert 0 < metrics["tileCount"] < full["tileCount"], (name, metrics)
            assert metrics["readbackBytes"] == w * h * 4 + 4 * metrics["tileCount"], (name, metrics)
            assert metrics["renderSequence"] == previous["renderSequence"] + 1
            previous = metrics
        assert replies[number-1][2] == original[:1, :1].tobytes()
        assert json.loads(replies[number][2])["renderSequence"] == previous["renderSequence"]
        assert replies[number+1][1] == replies[number+2][1] == 1
        assert b"Grain Synthesis requires the whole Viewer frame" in replies[number+2][2]
        assert replies[number+3][1] == 0 and replies[number+3][2] == original.tobytes()
        print(f"Regional {name}: exact packed pixels, resident source retained, "
              f"{full['tileCount']} full tiles, {full['readbackBytes']} full readback bytes")


def check_packed_strength(exe, base):
    width, height = 1027, 769
    y, x = np.mgrid[:height, :width]
    frame = np.stack((-.08 + 1.22 * x / width, .0001 + .95 * y / height,
                      .035 + .73 * ((x // 23 + y // 49) % 2), (x % 256) / 255), axis=-1).astype(np.float32)
    options = f"{base} --film-format 8 --halation-amount .8 --scatter-amount .15 --scanner-enabled true"
    grid = np.linspace(0, 1, 8193)
    decode = np.where(grid <= .04045, grid / 12.92, ((grid + .055) / 1.055) ** 2.4)
    encode = np.where(grid <= .0031308, 12.92 * grid, 1.055 * grid ** (1 / 2.4) - .055)
    baseline = np.interp(frame[..., [2, 1, 0]], grid, decode)
    env = {name: value for name, value in os.environ.items() if not name.startswith("SPEKTRAFILM_VULKAN_TILE_")}
    env.update(SPEKTRAFILM_VULKAN_TILE_MODE="tiled", SPEKTRAFILM_VULKAN_TILE_WIDTH="256",
               SPEKTRAFILM_VULKAN_TILE_HEIGHT="192")
    strengths = (0.0, .01, .19, .5, .83, .99, 1.0)
    for tiled in (False, True):
        requests = [b"REQUEST 1 " + frame_request(frame, options)]
        for number, strength in enumerate(strengths, 2):
            requests.append(f"REQUEST {number} REUSE8 {width} {height} {options} --viewer-strength {strength:.2f}\n".encode())
        requests.extend((
            f"REQUEST 9 REGION8 {width} {height} 237 173 327 122 {options} --viewer-strength 0.50\n".encode(),
            b"REQUEST 10 METRICS\n",
            f"REQUEST 11 REUSE8 {width} {height} {options} --viewer-strength NaN\n".encode(),
            f"REQUEST 12 REUSE8 {width} {height} {options} --enlarger-scale 1.2 --viewer-strength 0.50\n".encode(),
            f"REQUEST 13 REUSE8 {width} {height} {options} --input-color display_p3 --viewer-strength 0.50\n".encode(),
            f"REQUEST 14 REUSE {width} {height} {options}\n".encode(),
        ))
        capabilities, replies = run_numbered_preview(exe, b"".join(requests), env=env if tiled else None, timeout=55)
        assert capabilities["packedSrgbStrength"] is True and [row[0] for row in replies] == list(range(1, 15))
        assert all(row[1] == 0 for row in replies[:10]), [(row[0], row[2][:100]) for row in replies if row[1]]
        assert all(row[1] == 1 for row in replies[10:13]) and replies[13][1] == 0
        assert replies[13][2] == replies[0][2], "display requests must not change the RGB32F render"
        film = np.frombuffer(replies[0][2], dtype="<f4").reshape(frame.shape)
        linear_film = np.interp(film[..., [2, 1, 0]], grid, decode)
        total_differences = 0
        alpha = np.rint(frame[..., 3] * np.float32(255)).astype(np.uint8)
        for index, strength in enumerate(strengths, 1):
            result = np.frombuffer(replies[index][2], dtype=np.uint8).reshape(frame.shape)
            np.testing.assert_array_equal(result[..., 3], alpha)
            if strength == 1.0:
                rgb = np.clip(film[..., [2, 1, 0]], 0, 1).astype(np.float64)
            elif strength == 0.0:
                rgb = np.clip(frame[..., [2, 1, 0]], 0, 1).astype(np.float64)
            else:
                rgb = np.interp(baseline + strength * (linear_film - baseline), grid, encode)
            expected = np.rint(rgb * 255).astype(np.uint8)
            difference = np.abs(expected.astype(np.int16) - result[..., :3])
            assert difference.max() <= 1, (tiled, strength, difference.max())
            assert np.count_nonzero(difference) <= difference.size / 10000, (tiled, strength, np.count_nonzero(difference))
            total_differences += np.count_nonzero(difference)
        half = np.frombuffer(replies[4][2], dtype=np.uint8).reshape(frame.shape)
        regional = np.frombuffer(replies[8][2], dtype=np.uint8).reshape(122, 327, 4)
        # A regional request forces tiled rendering. Match the same tile layout
        # exactly, including the original alpha and full-frame source indexing.
        if tiled:
            np.testing.assert_array_equal(regional, half[173:295, 237:564])
        metrics = json.loads(replies[9][2])
        assert metrics["readbackBytes"] == 327 * 122 * 4 + 4 * metrics["tileCount"]
        print(f"{'Tiled' if tiled else 'Full'} packed strength: {total_differences} one-code RGB differences across "
              f"{width * height * 3 * len(strengths):,} comparisons, exact alpha, unchanged RGB32F output.")

    # Independently reproduce the managed transfer samples and matrices. Use a
    # smaller chart for the full matrix of host inputs and film output encodings.
    chart = frame[::3, ::3].copy()
    height, width = chart.shape[:2]
    region = (89, 61, 191, 127)
    x, y, w, h = region
    alpha = np.rint(chart[..., 3] * np.float32(255)).astype(np.uint8)
    source = chart[..., :3].astype(np.float64)
    matrices = {
        "adobe_rgb": ((1.39828, -.39828, 0), (0, 1, 0), (0, -.04294, 1.04294)),
        "prophoto": ((2.034218153, -.727536473, -.306681680), (-.228798056, 1.231730282, -.002932226),
                     (-.008555533, -.153286575, 1.161842108)),
        "linear_rec2020": ((1.660491002, -.587641139, -.072849863), (-.124550475, 1.132899897, -.008349423),
                            (-.018150763, -.100578898, 1.118729661)),
    }
    source_tables = {
        "srgb": decode,
        "adobe_rgb": grid ** (563 / 256),
        "prophoto": np.where(grid <= 1 / 32, grid / 16, grid ** 1.8),
        "linear_rec2020": None,
    }
    film_tables = {"srgb": decode, "rec709_gamma24": grid ** 2.4, "linear_rec709": None}
    for input_space, source_table in source_tables.items():
        linear_source = source if source_table is None else np.interp(source, grid, source_table)
        if input_space in matrices:
            linear_source = linear_source @ np.asarray(matrices[input_space]).T
        for output_space, film_table in film_tables.items():
            command = f"--input-color {input_space} --output-color {output_space} --mode scan"
            requests = [b"REQUEST 1 " + frame_request(chart, command)]
            for number, strength in enumerate(strengths, 2):
                requests.append(f"REQUEST {number} REUSE8 {width} {height} {command} --viewer-strength {strength}\n".encode())
            requests.append(f"REQUEST 9 REGION8 {width} {height} {x} {y} {w} {h} {command} --viewer-strength .5\n".encode())
            requests.append(f"REQUEST 10 REUSE {width} {height} {command}\n".encode())
            capabilities, replies = run_numbered_preview(exe, b"".join(requests), env=env, timeout=16)
            assert capabilities["packedColorStrength"] is True and all(status == 0 for _, status, _ in replies), [
                (number, payload[:120]) for number, status, payload in replies if status]
            assert replies[0][2] == replies[-1][2], (input_space, output_space)
            film = np.clip(np.frombuffer(replies[0][2], dtype="<f4").reshape(chart.shape)[..., :3], 0, 1).astype(np.float64)
            linear_film = film if film_table is None else np.interp(film, grid, film_table)
            differences = 0
            for index, strength in enumerate(strengths, 1):
                if strength == 1 and output_space == "srgb":
                    display = film
                elif strength == 0 and input_space == "srgb":
                    display = np.clip(source, 0, 1)
                else:
                    display = np.interp(linear_source + strength * (linear_film - linear_source), grid, encode)
                expected = np.rint(display[..., ::-1] * 255).astype(np.uint8)
                actual = np.frombuffer(replies[index][2], dtype=np.uint8).reshape(chart.shape)
                np.testing.assert_array_equal(actual[..., 3], alpha)
                error = np.abs(actual[..., :3].astype(np.int16) - expected)
                assert error.max() <= 1 and np.count_nonzero(error) <= error.size / 1000, (
                    input_space, output_space, strength, error.max(), np.count_nonzero(error))
                differences += np.count_nonzero(error)
            full = np.frombuffer(replies[4][2], dtype=np.uint8).reshape(chart.shape)
            assert replies[8][2] == full[y:y+h, x:x+w].tobytes(), (input_space, output_space)
            print(f"{input_space} to {output_space}: {differences} one-code differences across "
                  f"{width * height * 3 * len(strengths):,} samples, exact regional crop and alpha.")


def check_numeric_stage_vectors(exe, receipt):
    vectors = json.loads(receipt.read_text(encoding="utf-8"))
    dormant, active = vectors["Dormant"], vectors["Active"]
    restored = {key: active[key] for key in active.keys() - dormant.keys()}
    assert restored and all(restored[key] == value for key, value in vectors["Staged"].items())
    # Restore only the former dormant arguments and leave every stage driver off.
    legacy = dormant | restored
    frame = source_frame(None)[::2, ::2].copy()
    frame[..., 3] = np.linspace(.2, 1, frame.shape[1], dtype=np.float32)

    for mode, verb, bytes_per_pixel in (
        ("--native-preview-stream", "FRAME", 16),
        ("--native-preview-stream", "FRAME8", 4),
        ("--export-stream", "FRAME", 16),
    ):
        requests = b"".join(
            frame_request(frame, " ".join(f"--{key} {value}" for key, value in options.items()), verb=verb)
            for options in (dormant, legacy, active)
        )
        replies = run_stream(exe, requests + b"QUIT\n", mode=mode, timeout=45)
        assert len(replies) == 4 and replies[-1] == (0, b"")
        assert all(status == 0 and len(payload) == frame.shape[0] * frame.shape[1] * bytes_per_pixel
                   for status, payload in replies[:3])
        assert replies[0] == replies[1], f"{mode} {verb} changed with dormant detail options"
        assert replies[0] != replies[2], f"{mode} {verb} did not respond to active stages"
        print(f"PASS {mode} {verb}: omitting {len(restored)} dormant settings preserves every byte; the active look changes output.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--image", type=Path, help="Optional photograph. Defaults to a synthetic image.")
    parser.add_argument("--exe", type=Path, default=Path(__file__).resolve().parents[1]
                        / "build-ofx-still" / "Release" / "SpektraStillRenderer.exe")
    parser.add_argument("--spectral-stock-matrix", action="store_true", help="Check stock calibration and all spectral methods across input spaces.")
    parser.add_argument("--parameter-matrix", action="store_true", help="Check the compiled parameter descriptions against the Vulkan parser and renderer.")
    parser.add_argument("--adaptive-viewer", action="store_true", help="Compare packed tile layouts on a 33 MP chart using a physical GPU.")
    parser.add_argument("--regional-viewer", action="store_true", help="Compare regional and full-frame packed Viewer pixels.")
    parser.add_argument("--packed-strength", action="store_true", help="Check packed linear-light Viewer strength against the managed reference.")
    parser.add_argument("--numeric-stage-vectors", type=Path, help="Compare the active and dormant settings recorded by native optical QA.")
    parser.add_argument("--grain-density-cache", action="store_true", help="Compare reuse of grained density with forced recomputation.")
    parser.add_argument("--production-grain-plan", action="store_true", help="Verify active Production grain passes and tile borders.")
    parser.add_argument("--reference-worker", type=Path, help="Compare full-frame production-grain pixels to a previous build.")
    parser.add_argument("--scanner-cache", action="store_true", help="Compare scanner cache hits with forced recomputation.")
    parser.add_argument("--validation-transport", action="store_true", help="Verify clean image pipes with the Khronos validation layer installed.")
    parser.add_argument("--wide-scanner", action="store_true", help="Verify wide-radius scanner tiling and cache invalidation.")
    parser.add_argument("--wide-dir", action="store_true", help="Verify wide DIR tiling and cache invalidation.")
    parser.add_argument("--independent-optics", action="store_true", help="Check standalone diffusion and lens effects.")
    parser.add_argument("--gpu-memory-plans", action="store_true", help="Check tiled admission estimates against physical allocations.")
    args = parser.parse_args()
    base = "--stock kodak_portra_400 --paper kodak_portra_endura --input-color srgb"
    if args.production_grain_plan:
        check_production_grain_plan(args.exe, source_frame(args.image), base, args.reference_worker, args.validation_transport)
        return
    if args.independent_optics:
        check_independent_optics(args.exe, validation=args.validation_transport)
        return
    if args.validation_transport:
        check_validation_transport(args.exe, base)
        if args.scanner_cache:
            check_scanner_cache(args.exe, source_frame(args.image), base, validation=True)
        return
    if args.numeric_stage_vectors:
        check_numeric_stage_vectors(args.exe, args.numeric_stage_vectors)
        return
    if args.packed_strength:
        check_packed_strength(args.exe, base)
        return
    if args.regional_viewer:
        check_regional_viewer(args.exe, base)
        return
    if args.parameter_matrix:
        check_parameter_description(args.exe)
        return
    if args.spectral_stock_matrix:
        check_spectral_stock_matrix(args.exe)
        return
    if args.adaptive_viewer:
        check_adaptive_viewer(args.exe)
        return
    if args.wide_scanner:
        check_wide_scanner(args.exe, base)
        return
    if args.wide_dir:
        check_wide_dir(args.exe, base)
        return
    if args.gpu_memory_plans:
        check_gpu_memory_plans(args.exe, base)
        return
    frame = source_frame(args.image)
    if args.grain_density_cache:
        check_grain_density_cache(args.exe, frame, base)
        return
    if args.scanner_cache:
        check_scanner_cache(args.exe, frame, base)
        return
    check_stream(args.exe, frame, base)
    check_numbered_stream(args.exe, frame, base)
    check_resource_root(args.exe, base)
    check_export_stream(args.exe, frame, base)
    check_enlarger_cache(args.exe, frame, base)
    check_output_transfers(args.exe, frame, base)
    check_packed_readback(args.exe, base)
    check_metering_cache(args.exe, frame, base)
    check_print_optics_mode(args.exe, frame, base)
    check_optical_prerequisites(args.exe, frame, base)
    check_grain_prerequisites(args.exe, frame, base)
    check_negative_density_cache(args.exe, frame, base)
    check_grain_density_cache(args.exe, frame, base)
    check_scanner_cache(args.exe, frame, base)
    check_tiled_halation_peak_cache(args.exe, frame, base)
    check_tiled_parity(args.exe, base)
    check_independent_optics(args.exe)
    check_optical_scratch_lifetime(args.exe, base)
    check_gpu_budget(args.exe, base)
    baseline, seconds = render(args.exe, frame, base)
    print(f"Baseline {frame.shape[1]}Ãƒâ€”{frame.shape[0]} in {seconds * 1000:.0f} ms")

    cases = {
        "halation": "--halation-amount 3 --halation-scale 3 --halation-boost 5",
        "camera diffusion": "--camera-diffusion-family pro_mist --camera-diffusion-strength 1.5",
        "print diffusion": "--print-diffusion-family black_pro_mist --print-diffusion-strength 1.5",
        "scanner glare and MTF": "--scanner-enabled true --scanner-glare 0.1 --scanner-mtf 15",
        "scanner sharpening": "--scanner-enabled true --scanner-unsharp-radius 60 --scanner-unsharp-amount 3",
        "production grain": "--grain-model production --grain-amount 1.6",
        "synthesis grain": "--grain-model synthesis --grain-synthesis-samples 12 --grain-synthesis-cell-cap 8",
        "spatial DIR": "--dir-amount 1.5 --dir-diffusion 80 --dir-tail-weight 0.3",
        "enlarger crop": "--enlarger-scale 1.2 --enlarger-x 4 --enlarger-y 3",
        "standard film push": "--film-push-pull 1.7",
        "experimental film push": "--film-push-pull 1.7 --film-push-pull-mode experimental",
        "negative bleach bypass": "--negative-bleach-bypass 0.9",
        "scan negative": "--mode scan",
        "invert negative scan": "--mode scan_inverted",
    }
    for label, settings in cases.items():
        actual, seconds = render(args.exe, frame, f"{base} {settings}")
        delta = float(np.mean(np.abs(actual[..., :3] - baseline[..., :3]))) * 255
        if delta <= 0.01:
            raise AssertionError(f"{label} did not change the output ({delta:.3f}/255)")
        print(f"{label:24s} mean RGB change {delta:7.3f}/255 in {seconds * 1000:.0f} ms")
        if label == "enlarger crop":
            expected, _ = render(args.exe, reference_crop(frame), base)
            np.testing.assert_allclose(actual, expected, rtol=2e-4, atol=2e-4)
    for stock in ("kodak_portra_400", "fujifilm_provia_100f"):
        options = f"--stock {stock} --input-color srgb"
        forward, _ = render(args.exe, frame, f"{options} --mode scan")
        inverted, _ = render(args.exe, frame, f"{options} --mode scan_inverted")
        delta = np.mean(np.abs(forward[..., :3] - inverted[..., :3])) * 255
        if delta <= 0.01:
            raise AssertionError(f"Scan inversion did not change the scan output for {stock}")
        print(f"{stock:24s} mean RGB scan inversion change {delta:7.3f}/255")


if __name__ == "__main__":
    main()
