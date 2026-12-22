"""Writes cart.rbxm, the small binary Roblox model RbxFormatTests reads (python make_cart_rbxm.py).

Built from the published description of the format (dom.rojo.space/binary.html), not from the C# reader, and drawn
by hand so no file of Roblox's or of another creator is in the repository. It has what a downloaded model has:
referents out of order, several instances per class (interleaved arrays), both kinds of rotation, joints, a shared
string, and chunks stored plain, as LZ4 and as Zstandard, plus one property of a type nobody knows.
"""
import hashlib
import os
import struct

MODEL, BODY, WHEEL, LAMP, SCRIPT, JOINT, LOOSE = 7, 12, 3, 5, 0, 20, 9


def interleave(rows):
    return bytes(row[b] for b in range(len(rows[0])) for row in rows)


def ints(values, width=4):
    bits = width * 8
    return interleave([(((v << 1) ^ (v >> (bits - 1))) & ((1 << bits) - 1)).to_bytes(width, "big") for v in values])


def uints(values):
    return interleave([v.to_bytes(4, "big") for v in values])


def floats(values):
    raw = [struct.unpack(">I", struct.pack(">f", v))[0] for v in values]
    return uints([((u << 1) | (u >> 31)) & 0xFFFFFFFF for u in raw])


def refs(values):
    return ints([v - (values[i - 1] if i else 0) for i, v in enumerate(values)])


def text(s):
    raw = s if isinstance(s, bytes) else s.encode("utf-8")
    return struct.pack("<I", len(raw)) + raw


def texts(values):
    return b"".join(text(v) for v in values)


def cframes(frames):
    """Each a (rotation, position); the rotation a table id or nine numbers."""
    turns = b"".join(bytes([r]) if isinstance(r, int) else b"\0" + struct.pack("<9f", *r) for r, _ in frames)
    return turns + b"".join(floats([p[axis] for _, p in frames]) for axis in range(3))


def lz4(data):
    """A greedy LZ4 block: real matches, and the last five bytes always literals."""
    def length(n):
        return b"" if n < 15 else b"\xff" * ((n - 15) // 255) + bytes([(n - 15) % 255])

    out, seen, start, i = b"", {}, 0, 0
    while i < len(data) - 12:
        at = seen.get(data[i:i + 4])
        seen[data[i:i + 4]] = i
        if at is None:
            i += 1
            continue
        n = 4
        while i + n < len(data) - 5 and data[at + n] == data[i + n]:
            n += 1
        lit = data[start:i]
        out += bytes([min(len(lit), 15) << 4 | min(n - 4, 15)]) + length(len(lit)) + lit + struct.pack("<H", i - at) + length(n - 4)
        i += n
        start = i
    lit = data[start:]
    return out + bytes([min(len(lit), 15) << 4]) + length(len(lit)) + lit


def zstd(data):
    """One Zstandard frame of a single raw block (up to 255 bytes)."""
    assert len(data) < 256
    return b"\x28\xb5\x2f\xfd\x20" + bytes([len(data)]) + (1 | len(data) << 3).to_bytes(3, "little") + data


def chunk(name, body, pack=lz4):
    packed = pack(body) if pack else b""
    return name + struct.pack("<III", len(packed), len(body), 0) + (packed or body)


def inst(class_id, name, referents, pack=lz4):
    return chunk(b"INST", struct.pack("<I", class_id) + text(name) + b"\0" + struct.pack("<I", len(referents)) + refs(referents), pack)


def prop(class_id, name, type_id, values, pack=lz4):
    return chunk(b"PROP", struct.pack("<I", class_id) + text(name) + bytes([type_id]) + values, pack)


tilted = (0.0, 0.0, 1.0, 0.6, 0.8, 0.0, -0.8, 0.6, 0.0)
physics = b"made-up collision bytes " * 6
source = "local wheel = script.Parent.Parent.Wheel\n" + "wheel.CFrame *= CFrame.Angles(0.1, 0, 0)\n" * 4
parts = [BODY, WHEEL, LAMP]

chunks = [
    chunk(b"META", struct.pack("<I", 1) + text("ExplicitAutoJoints") + text("true")),
    chunk(b"SSTR", struct.pack("<II", 0, 1) + hashlib.md5(physics).digest() + text(physics)),
    inst(0, "Model", [MODEL], pack=None),
    inst(1, "Part", parts),
    inst(2, "Script", [SCRIPT]),
    inst(3, "Motor6D", [JOINT, LOOSE]),
    prop(0, "Name", 0x01, text("Cart")),
    prop(0, "PrimaryPart", 0x13, refs([BODY])),
    prop(0, "WorldPivotData", 0x1E, b"\x10" + cframes([(0x02, (0.0, 0.0, 0.0))]) + b"\x02\0"),
    prop(1, "Name", 0x01, texts(["Body", "Wheel", "Lamp"]), pack=zstd),
    prop(1, "size", 0x0E, floats([6, 2, 0.5]) + floats([1.5, 2, 1]) + floats([3, 0.4, 0.5])),
    prop(1, "CFrame", 0x10, cframes([(0x02, (10, 4.25, -3)), (tilted, (8, 3, -4.75)), (0x14, (13, 5, -3))])),
    prop(1, "Color3uint8", 0x1A, bytes([163, 27, 255]) + bytes([75, 42, 244]) + bytes([12, 53, 0]), pack=None),
    prop(1, "Anchored", 0x02, bytes([1, 0, 1]), pack=None),
    prop(1, "Material", 0x12, uints([512, 1088, 288])),
    prop(1, "Transparency", 0x04, floats([0, 0, 0.35])),
    prop(1, "CollisionGroupId", 0x03, ints([0, -7, 300])),
    prop(1, "SourceAssetId", 0x1B, ints([-1, 9_000_000_000, 5392132809], 8)),
    prop(1, "PhysicalConfigData", 0x1C, uints([0, 0, 0])),
    prop(1, "CustomPhysicalProperties", 0x19, b"\0" + b"\1" + struct.pack("<5f", 2, 0.5, 0.25, 1, 1) + b"\0"),
    prop(1, "Someday", 0x7F, b"\1\2\3\4\5\6", pack=None),
    prop(2, "Name", 0x01, text("Drive")),
    prop(2, "Source", 0x01, text(source)),
    prop(3, "Name", 0x01, texts(["Axle", "Loose"])),
    prop(3, "Part0", 0x13, refs([BODY, LAMP])),
    prop(3, "Part1", 0x13, refs([WHEEL, -1])),
    prop(3, "C0", 0x10, cframes([(0x02, (-2, -1.25, -1.75)), (0x02, (0, 0, 0))])),
    chunk(b"PRNT", b"\0" + struct.pack("<I", 7)
          + refs([SCRIPT, BODY, WHEEL, LAMP, JOINT, LOOSE, MODEL])
          + refs([BODY, MODEL, MODEL, MODEL, BODY, LAMP, -1])),
    chunk(b"END\0", b"</roblox>", pack=None),
]

with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "cart.rbxm"), "wb") as out:
    out.write(b"<roblox!\x89\xff\x0d\x0a\x1a\x0a" + struct.pack("<HII", 0, 4, 7) + b"\0" * 8 + b"".join(chunks))
