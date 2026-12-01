import sys
from functools import lru_cache
from math import ceil, floor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).with_name("vision-packages")))
import cv2
import numpy as np


def main():
    if sys.argv[1:] == ["--worker"]:
        serve(sys.stdin.buffer, sys.stdout)
        return
    if sys.argv[1] == "--field":
        frame = read_image(Path(sys.argv[2]), cv2.IMREAD_COLOR)
        print(dispatch(frame, ["field"]))
        return
    frame = read_image(Path(sys.argv[1]), cv2.IMREAD_COLOR)
    print(dispatch(frame, ["marker", *sys.argv[2:]]))


def serve(source, sink):
    for header in iter(source.readline, b""):
        fields = header.decode("ascii").split()
        payload = source.read(int(fields.pop(0)))
        frame = cv2.imdecode(np.frombuffer(payload, np.uint8), cv2.IMREAD_COLOR)
        print(dispatch(frame, fields), file=sink, flush=True)


def dispatch(frame, args):
    if frame is None:
        return ""
    if args in (["field"], ["field-candidate"]):
        candidate = args[0] == "field-candidate"
        result = find_field(frame, min_confidence=0.82 if candidate else 0.85)
        if result is None:
            return ""
        kiosk, plots, confidence, recovered_corner = result
        dimensions = (*kiosk, *(value for point in plots for value in point))
        values = (int(confidence * 1000), int(recovered_corner), *dimensions) if candidate else dimensions
        return " ".join(map(str, values))
    if args[0] == "sold-slots":
        positions = list(map(int, args[1:]))
        return " ".join(map(str, find_sold_slots(frame, zip(positions[::2], positions[1::2]))))
    if args[0] == "sprite":
        rect = find_sprite(frame, args[1], tuple(map(int, args[2:])))
    else:
        rect = find_marker(frame, args[1:])
    return " ".join(map(str, rect)) if rect is not None else ""


SPRITE_THRESHOLDS = {
    "seed": 0.71, "sickle": 0.72, "wheat": 0.80,
    "shopClose": 0.83, "listingClose": 0.83, "adIcon": 0.80, "soldBadge": 0.82,
}


@lru_cache(maxsize=None)
def sprite_image(key):
    path = Path(__file__).with_name("vision-templates") / (key + ".png")
    return read_image(path, cv2.IMREAD_COLOR) if path.is_file() else None


def find_sprite(frame, key, bounds):
    threshold = SPRITE_THRESHOLDS.get(key)
    if threshold is None:
        return None
    template = sprite_image(key)
    if template is None:
        return None
    left, top, right, bottom = bounds
    left, top = max(0, left), max(0, top)
    right, bottom = min(frame.shape[1], right), min(frame.shape[0], bottom)
    patch = frame[top:bottom, left:right]
    best = None
    scales = (0.76, 0.88, 1.0, 1.12, 1.25) if key in {"seed", "sickle"} else (0.90, 1.0, 1.10)
    for scale in scales:
        width, height = (round(size * scale) for size in template.shape[1::-1])
        if patch.shape[1] < width or patch.shape[0] < height:
            continue
        sample = cv2.resize(template, (width, height), interpolation=cv2.INTER_LINEAR)
        scores = cv2.matchTemplate(patch, sample, cv2.TM_CCOEFF_NORMED)
        _, score, _, (x, y) = cv2.minMaxLoc(scores)
        if score >= threshold and (best is None or score > best[0]):
            best = (score, left + x, top + y, width, height)
    return best[1:] if best is not None else None


def find_sold_slots(frame, centers):
    # Only match the sign and gold badge. Buyer names and prices change.
    return [
        index
        for index, (x, y) in enumerate(centers)
        if find_sprite(frame, "soldBadge", (x - 73, y - 97, x + 70, y + 22)) is not None
    ]


def find_marker(frame, args):
    raw_x, raw_y, raw_width, raw_height, raw_radius, samples, *mode = args
    x, y, width, height, radius = map(int, (raw_x, raw_y, raw_width, raw_height, raw_radius))
    left, top = max(0, x - radius), max(0, y - radius)
    right = min(frame.shape[1], x + width + radius)
    bottom = min(frame.shape[0], y + height + radius)
    if right - left < width or bottom - top < height:
        return None
    if mode in (["sickle"], ["stall"]):
        mask = read_image(Path(__file__).with_name(mode[0] + "-mask.png"), cv2.IMREAD_GRAYSCALE)
        template = cv2.resize(mask, (width, height), interpolation=cv2.INTER_NEAREST)
        patch = frame[top:bottom, left:right]
        light = neutral_white(patch) if mode == ["sickle"] else striped_canopy(patch)
        scores = cv2.matchTemplate(light, template, cv2.TM_CCOEFF_NORMED)
        _, score, _, location = cv2.minMaxLoc(scores)
        return (left + location[0], top + location[1]) if score >= 0.60 else None
    rgb = np.fromstring(samples, sep=",", dtype=np.int32)
    if rgb.size != 64:
        return None
    template = np.stack((rgb & 255, (rgb >> 8) & 255, rgb >> 16), axis=1).astype(np.uint8)
    template = cv2.resize(template.reshape(8, 8, 3), (width, height), interpolation=cv2.INTER_LINEAR)
    matches = cv2.matchTemplate(frame[top:bottom, left:right], template, cv2.TM_SQDIFF)
    _, _, location, _ = cv2.minMaxLoc(matches)
    return left + location[0], top + location[1]


def read_image(path, mode):
    return cv2.imdecode(np.frombuffer(path.read_bytes(), dtype=np.uint8), mode)


def find_kiosk(frame):
    mask = striped_canopy(frame)
    template = read_image(Path(__file__).with_name("stall-mask.png"), cv2.IMREAD_GRAYSCALE)
    scores = []
    for width in range(26, 69, 2):
        height = round(template.shape[0] * width / template.shape[1])
        shape = cv2.resize(template, (width, height), interpolation=cv2.INTER_NEAREST)
        _, score, _, (x, y) = cv2.minMaxLoc(cv2.matchTemplate(mask, shape, cv2.TM_CCOEFF_NORMED))
        scores.append((score, x, y, width, height))
    score, x, y, width, height = max(scores)
    return (x, y, width, height) if score >= 0.60 else None


def find_field(frame, min_confidence):
    kiosk = find_kiosk(frame)
    if kiosk is None:
        return None
    height, width = frame.shape[:2]
    # Isometric ground axes. Four visible corners establish the full plot grid.
    slope = 0.51
    shift = height / (2 * slope)
    transform = np.float32([[0.5, -0.5 / slope, shift], [0.5, 0.5 / slope, 0]])
    extent = int(width / 2 + shift) + 1
    grid = field_corners(frame, kiosk, transform, extent, shift, slope, kiosk[2] * 0.63, min_confidence)
    if grid is None:
        return None
    plots, confidence, recovered_corner = grid
    return kiosk, plots, confidence, recovered_corner


@lru_cache(maxsize=8)
def corner_templates(kiosk_width):
    path = Path(__file__).with_name("vision-templates") / "field-corners.png"
    if not path.is_file():
        return None
    atlas = read_image(path, cv2.IMREAD_COLOR)
    tile = 24
    size = max(6, round(tile * kiosk_width / 84))
    return tuple(tuple(cv2.resize(
        atlas[row:row + tile, col:col + tile], (size, size), interpolation=cv2.INTER_AREA)
        for row in range(0, atlas.shape[0], tile)) for col in range(0, atlas.shape[1], tile))


def field_corners(frame, kiosk, transform, extent, shift, slope, pitch, min_confidence):
    templates = corner_templates(kiosk[2])
    if templates is None:
        return None
    height, width = frame.shape[:2]
    flat = cv2.warpAffine(frame, transform * 0.5, ((extent + 1) // 2,) * 2)
    groups = [corner_peaks(flat, variants, kiosk, shift, slope, width, height) for variants in templates]
    tolerance = 0.26 * pitch
    candidates = []
    recovered_candidates = []
    for score, left, top in groups[0]:
        for top_score, right, top_other in groups[1]:
            columns = grid_span(right - left, pitch)
            if columns == 0 or abs(top - top_other) > tolerance:
                continue
            for bottom_score, left_other, bottom in groups[2]:
                rows = grid_span(bottom - top, pitch)
                if rows == 0 or rows * columns < 4 or abs(left - left_other) > tolerance:
                    continue
                last = next((point for point in groups[3]
                             if abs(point[1] - right) <= tolerance and abs(point[2] - bottom) <= tolerance), None)
                recovered = last is None
                if recovered:
                    if min_confidence >= 0.85 or min(score, top_score, bottom_score) < 0.84:
                        continue
                    last = corner_near(flat, templates[3], right, bottom, tolerance)
                    if last is None:
                        continue
                    _, u, v = last
                    game_x, game_y = u + v - shift, (v - u + shift) * slope
                    if not (kiosk[0] + kiosk[2] <= game_x < width - 8 and 8 < game_y < height - 8):
                        continue
                confidence = (score + top_score + bottom_score + last[0]) / 4
                if confidence < (0.81 if recovered else min_confidence):
                    continue
                bounds = ((left + left_other) / 2, (top + top_other) / 2,
                          (right + last[1]) / 2, (bottom + last[2]) / 2)
                (recovered_candidates if recovered else candidates).append((confidence, bounds, columns, rows))
    recovered = not candidates and bool(recovered_candidates)
    candidates = candidates or recovered_candidates
    if not candidates:
        return None
    confidence, bounds, columns, rows = max(candidates)
    ambiguity_floor = 0.85 if confidence >= 0.85 else 0.83 if confidence >= 0.83 else min_confidence
    if recovered:
        ambiguity_floor = 0.81
    if any(score >= ambiguity_floor and score > confidence - 0.025 and (cols, count) != (columns, rows)
           and sum(abs(a - b) for a, b in zip(rect, bounds)) > pitch
           for score, rect, cols, count in candidates):
        return None
    left, top, right, bottom = bounds
    plots = []
    for col in range(columns):
        u = left + (col + 0.5) * (right - left) / columns
        order = range(rows) if col % 2 == 0 else range(rows - 1, -1, -1)
        for row in order:
            v = top + (row + 0.5) * (bottom - top) / rows
            plots.append((round(u + v - shift), round((v - u + shift) * slope)))
    return plots, confidence, recovered


def corner_near(flat, variants, u, v, tolerance):
    size = variants[0].shape[0]
    left = max(0, ceil((u - tolerance - size) / 2))
    top = max(0, ceil((v - tolerance - size) / 2))
    right = min(flat.shape[1] - size, floor((u + tolerance - size) / 2))
    bottom = min(flat.shape[0] - size, floor((v + tolerance - size) / 2))
    if right < left or bottom < top:
        return None
    search = flat[top:bottom + size, left:right + size]
    best = None
    for template in variants:
        _, score, _, (x, y) = cv2.minMaxLoc(cv2.matchTemplate(search, template, cv2.TM_CCOEFF_NORMED))
        if score >= 0.58 and (best is None or score > best[0]):
            best = (score, 2 * (left + x) + size, 2 * (top + y) + size)
    return best


def grid_span(distance, pitch):
    tiles = round(distance / pitch)
    return tiles if tiles >= 1 and abs(distance - tiles * pitch) <= 0.35 * pitch else 0


def corner_peaks(flat, templates, kiosk, shift, slope, width, height):
    peaks = []
    for template in templates:
        scores = cv2.matchTemplate(flat, template, cv2.TM_CCOEFF_NORMED)
        size = template.shape[0]
        for _ in range(15):
            _, score, _, (u, v) = cv2.minMaxLoc(scores)
            if score < 0.61:
                break
            scores[max(0, v - 5):v + 6, max(0, u - 5):u + 6] = 0
            x, y = 2 * u + size, 2 * v + size
            game_x, game_y = x + y - shift, (y - x + shift) * slope
            if kiosk[0] + kiosk[2] <= game_x < width - 8 and 8 < game_y < height - 8:
                peaks.append((score, x, y))
    unique = []
    for peak in sorted(peaks, reverse=True):
        if all(abs(found[1] - peak[1]) + abs(found[2] - peak[2]) > 10 for found in unique):
            unique.append(peak)
    return unique[:24]


def neutral_white(image):
    lowest = image.min(axis=2)
    highest = image.max(axis=2)
    return ((lowest >= 145) & (highest - lowest <= 42)).astype(np.uint8) * 255


def striped_canopy(image):
    blue, green, red = image.astype(np.int16).transpose(2, 0, 1)
    white = (red > 175) & (green > 165) & (blue > 145) & (red - blue < 80)
    red_stripe = (red > 165) & (red - green > 70) & (red - blue > 70) & (green < 143)
    return np.where(white, 255, np.where(red_stripe, 115, 0)).astype(np.uint8)


if __name__ == "__main__":
    main()
