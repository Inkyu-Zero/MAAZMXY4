"""Decode the checked-in RGB PNG fixtures without Qt, Pillow or another project."""
import struct
import zlib


# The SWF fixtures are rendered in a neutral viewport. Compose the missing
# province/mode separately, using fixed positions independent of the tested
# pipeline. Keep each sprite's scale and all three original button states.
_STAGE_MAPS = {
    # stage: (translation, province marker, x, y)
    26: ((40, 17), "hubs/town2-0.png", 610, 195),
    38: ((279, -91), "hubs/town3-0.png", 702, 268),
    43: ((-95, 134), "hubs/town4-0.png", 931, 501),
    45: ((186, 40), "hubs/town4-0.png", 931, 501),
    47: (None, "scroll/town5-00.png", 100, 452),
    65: ((-263, 110), "scroll/town6-23.png", 575, 200),
}


def read_stage_state(directory, case, *, province=True, normal=True):
    """Place independently rendered button states in the authored endpoint view."""
    import numpy as np

    pixels = read_png_bgr(directory / case['file'])
    translation, marker, mx, my = _STAGE_MAPS.get(case["stage"], (None, None, 0, 0))
    translation = case.get("viewport_translation", translation)
    if translation:
        dx, dy = translation
        background = pixels[0, 0].copy()
        # The fixture's only foreground above the bottom task button is the
        # complete SWF sprite. Keep its independent resampling and all states.
        y, x = np.nonzero(np.any(pixels[:600] != background, axis=2))
        assert np.all((x+dx >= 0) & (x+dx < pixels.shape[1]) & (y+dy >= 0) & (y+dy < 600))
        sprite = pixels[y, x].copy()
        pixels[y, x] = background
        pixels[y+dy, x+dx] = sprite
    if marker:
        images = directory.parents[3] / "assets/resource/base/image/navigation"
        def place(name, left, top):
            part = read_png_bgr(images / name)
            h, w = part.shape[:2]
            pixels[top:top+h, left:left+w] = part
        if province:
            place(marker, mx, my)
        if normal and case["stage"] != 26:
            place("scroll/normal-mode.png", 1016, 604)
    return pixels


def read_png_bgr(path):
    import numpy as np

    raw = path.read_bytes()
    if raw[:8] != b'\x89PNG\r\n\x1a\n':
        raise ValueError('Not a PNG fixture')
    offset, compressed, header = 8, bytearray(), None
    while offset < len(raw):
        length = struct.unpack_from('>I', raw, offset)[0]
        kind = raw[offset + 4:offset + 8]
        data = raw[offset + 8:offset + 8 + length]
        if kind == b'IHDR':
            header = struct.unpack('>IIBBBBB', data)
        elif kind == b'IDAT':
            compressed.extend(data)
        offset += length + 12
    if header is None:
        raise ValueError('Missing PNG header')
    width, height, depth, color, compression, filtering, interlace = header
    if depth != 8 or color not in (2, 6) or compression or filtering or interlace:
        raise ValueError('Fixture must be non-interlaced RGB/RGBA8')
    channels = 3 if color == 2 else 4
    stride = width * channels
    decoded = zlib.decompress(compressed)
    if len(decoded) != height * (stride + 1):
        raise ValueError('Invalid PNG fixture dimensions')
    pixels, prior = bytearray(), bytearray(stride)
    for y in range(height):
        start = y * (stride + 1)
        method = decoded[start]
        row = bytearray(decoded[start + 1:start + stride + 1])
        if method:
            for x in range(stride):
                left = row[x - channels] if x >= channels else 0
                above = prior[x]
                corner = prior[x - channels] if x >= channels else 0
                if method == 1:
                    prediction = left
                elif method == 2:
                    prediction = above
                elif method == 3:
                    prediction = (left + above) // 2
                elif method == 4:
                    p = left + above - corner
                    distances = (abs(p - left), abs(p - above), abs(p - corner))
                    prediction = (left, above, corner)[distances.index(min(distances))]
                else:
                    raise ValueError('Invalid PNG filter')
                row[x] = (row[x] + prediction) & 255
        pixels.extend(row)
        prior = row
    return np.frombuffer(pixels, dtype=np.uint8).reshape(height, width, channels)[:, :, :3][:, :, ::-1].copy()
