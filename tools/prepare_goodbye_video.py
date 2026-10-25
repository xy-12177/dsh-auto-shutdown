"""Build runtime-only transparent video sprites from the user's source footage.

Development dependencies: numpy, opencv-python, Pillow, onnxruntime. Neither
the source MP4 nor the segmentation model is required by the installed plugin.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
from pathlib import Path
import sys
import time


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--model", type=Path, required=True)
    parser.add_argument("--runtime-path", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--cache-dir", type=Path)
    parser.add_argument("--start-frame", type=int, default=16)
    parser.add_argument("--end-frame", type=int, default=43)
    args = parser.parse_args()
    if args.runtime_path:
        sys.path.insert(0, str(args.runtime_path.resolve()))
    import cv2
    import numpy as np
    import onnxruntime as ort
    from PIL import Image

    expected_model_hash = "f15622d853e8260172812b657053460e20806f04b9e05147d49af7bed31a6e99"
    if hashlib.sha256(args.model.read_bytes()).hexdigest() != expected_model_hash:
        raise ValueError("Unexpected anime segmentation model checksum")
    source_hash = hashlib.sha256(args.source.read_bytes()).hexdigest()
    if args.cache_dir:
        args.cache_dir.mkdir(parents=True, exist_ok=True)
    cv2.setNumThreads(1)
    options = ort.SessionOptions()
    options.intra_op_num_threads = 4
    options.inter_op_num_threads = 1
    session = ort.InferenceSession(str(args.model), sess_options=options,
                                   providers=["CPUExecutionProvider"])
    model_input = session.get_inputs()[0]
    size = int(model_input.shape[2])
    capture = cv2.VideoCapture(str(args.source))
    if not capture.isOpened():
        raise ValueError("Cannot decode source MP4")
    source_fps = capture.get(cv2.CAP_PROP_FPS)
    source_count = int(capture.get(cv2.CAP_PROP_FRAME_COUNT))
    source_width = int(capture.get(cv2.CAP_PROP_FRAME_WIDTH))
    source_height = int(capture.get(cv2.CAP_PROP_FRAME_HEIGHT))
    if not 0 <= args.start_frame < args.end_frame < source_count:
        raise ValueError("Invalid source frame range")
    if (source_width, source_height) != (960, 720):
        raise ValueError("The fixed portrait crop requires the inspected 960x720 source")

    # The keyboard occludes the torso below this line. Preserve actual footage
    # above it; do not generate missing anatomy or leave keyboard-shaped holes.
    left, top, right, bottom = crop = (275, 55, 800, 505)
    feather_height = 24
    cell_width, cell_height, columns = 320, 360, 8
    portrait_width = 296
    portrait_height = round((bottom - top) * portrait_width / (right - left))
    offset = ((cell_width - portrait_width) // 2, 20)
    args.output.mkdir(parents=True, exist_ok=True)
    cells = {}
    started = time.monotonic()
    try:
        for index in range(args.start_frame, args.end_frame + 1):
            capture.set(cv2.CAP_PROP_POS_FRAMES, index)
            ok, bgr = capture.read()
            if not ok:
                raise ValueError(f"Cannot decode source frame {index}")
            rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
            resized_height = round(source_height * size / source_width)
            pad_y = (size - resized_height) // 2
            tensor = np.zeros((size, size, 3), dtype=np.float32)
            tensor[pad_y:pad_y + resized_height] = cv2.resize(
                rgb, (size, resized_height), interpolation=cv2.INTER_LINEAR) / 255.0
            cache_file = (args.cache_dir / f"{source_hash[:16]}-{expected_model_hash[:16]}-{index:04d}.npy"
                          if args.cache_dir else None)
            if cache_file and cache_file.exists():
                alpha = np.load(cache_file, allow_pickle=False)
                if alpha.shape != (source_height, source_width):
                    raise ValueError("Cached mask dimensions do not match the source")
            else:
                prediction = session.run(None, {
                    model_input.name: tensor.transpose(2, 0, 1)[None]
                })[0][0, 0]
                alpha = cv2.resize(prediction[pad_y:pad_y + resized_height],
                                   (source_width, source_height),
                                   interpolation=cv2.INTER_LINEAR)
                if cache_file:
                    np.save(cache_file, alpha, allow_pickle=False)
            alpha = np.clip((alpha - 0.015) / 0.975, 0.0, 1.0)
            # Remove tiny floating HUD marks and thin overlay strokes without
            # selecting only a largest component or temporally smearing hands.
            kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (3, 3))
            solid = cv2.morphologyEx(np.uint8(alpha > 0.22), cv2.MORPH_OPEN, kernel)
            labels_count, labels, stats, _ = cv2.connectedComponentsWithStats(solid, 8)
            retained = np.zeros_like(solid)
            for label in range(1, labels_count):
                if stats[label, cv2.CC_STAT_AREA] >= 48:
                    retained[labels == label] = 1
            support = cv2.dilate(retained, kernel)
            alpha *= support
            # A shallow curved fade avoids a ruler-straight portrait cutoff.
            # Keep the lift small so the raised wrist and sleeve stay intact.
            horizontal = ((np.arange(source_width, dtype=np.float32) -
                           (left + right) / 2) / ((right - left) / 2))
            cutoff = bottom - 16 * np.minimum(horizontal * horizontal, 1.0)
            fade = np.clip((cutoff[None, :] -
                            np.arange(source_height, dtype=np.float32)[:, None]) /
                           feather_height, 0.0, 1.0)
            alpha *= fade * fade * (3 - 2 * fade)
            portrait_rgb = rgb[top:bottom, left:right]
            portrait_alpha = alpha[top:bottom, left:right]
            rgba = np.dstack((portrait_rgb, np.rint(portrait_alpha * 255).astype(np.uint8)))
            rgba[rgba[:, :, 3] == 0, :3] = 0
            portrait = Image.fromarray(rgba).resize(
                (portrait_width, portrait_height), Image.Resampling.LANCZOS)
            cell = Image.new("RGBA", (cell_width, cell_height))
            cell.paste(portrait, offset)
            # Cropping can detach a sliver of the occluded tail at the far
            # right. Remove only tiny edge components, never an interior hand.
            pixels = np.array(cell)
            count, parts, boxes, _ = cv2.connectedComponentsWithStats(
                np.uint8(pixels[:, :, 3] > 24), 8)
            for part in range(1, count):
                if (boxes[part, cv2.CC_STAT_AREA] < 160 and
                        boxes[part, cv2.CC_STAT_LEFT] >= cell_width - 40):
                    fragment = cv2.dilate(np.uint8(parts == part),
                                          np.ones((3, 3), np.uint8))
                    pixels[fragment > 0] = 0
            cell = Image.fromarray(pixels)
            cells[index] = cell
            if (index - args.start_frame) % 4 == 0 or index == args.end_frame:
                print(f"Matted source frame {index}/{args.end_frame} "
                      f"({time.monotonic() - started:.1f}s)", flush=True)
    finally:
        capture.release()

    # Forward/reverse uses only real source frames and has identical neighbours
    # at the loop boundary. No bone deformation or double-image crossfade.
    order = list(range(args.start_frame, args.end_frame + 1))
    order += list(range(args.end_frame - 1, args.start_frame, -1))
    # Lead with open eyes and the raised greeting instead of a sleepy blink.
    phase_offset = min(4, len(order) - 1)
    order = order[phase_offset:] + order[:phase_offset]
    rows = math.ceil(len(order) / columns)
    atlas = Image.new("RGBA", (columns * cell_width, rows * cell_height))
    for position, index in enumerate(order):
        atlas.paste(cells[index], ((position % columns) * cell_width,
                                  (position // columns) * cell_height))
    atlas.save(args.output / "atlas.png", optimize=True)
    metadata = {
        "version": 1,
        "frameWidth": cell_width,
        "frameHeight": cell_height,
        "columns": columns,
        "frameCount": len(order),
        "framesPerSecond": source_fps,
        "atlas": "atlas.png",
        "source": {
            "filename": args.source.name,
            "sha256": source_hash,
            "width": source_width,
            "height": source_height,
            "frames": source_count,
            "startFrame": args.start_frame,
            "endFrameInclusive": args.end_frame,
            "playback": "forward-reverse",
            "initialSourceFrame": order[0],
            "loopPhaseOffset": phase_offset,
            "portraitCrop": list(crop),
            "lowerEdgeFeatherPixels": feather_height,
            "lowerEdgeSideLiftPixels": 16,
            "lowerEdgeShape": "shallow-arc",
        },
        "processing": {
            "model": "SkyTNT/anime-segmentation isnetis.onnx",
            "modelSha256": expected_model_hash,
            "modelUrl": "https://huggingface.co/skytnt/anime-seg/blob/main/isnetis.onnx",
        },
    }
    (args.output / "animation.json").write_text(
        json.dumps(metadata, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"Saved {len(order)} frames at {source_fps:g}fps, "
          f"{len(order) / source_fps:.2f}s loop; atlas {atlas.size}", flush=True)


if __name__ == "__main__":
    main()
