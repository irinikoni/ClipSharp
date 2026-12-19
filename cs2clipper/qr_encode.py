"""Zero-dependency ISO/IEC 18004 QR Code encoder (Byte mode, ECC Level M, Versions 1-6).

Generates QR matrices locally so Steam Mobile App QR challenge URLs never leave the machine
or get sent to any third-party QR rendering API.
"""

from __future__ import annotations

# Version -> (total_codewords, data_codewords, ec_per_block, num_blocks, align_center_or_None)
# Exact ISO/IEC 18004 Table 9 parameters for Error Correction Level M (15% recovery).
_VERSION_SPECS_M: dict[int, tuple[int, int, int, int, int | None]] = {
    1: (26, 16, 10, 1, None),
    2: (44, 28, 16, 1, 18),
    3: (70, 44, 26, 1, 22),
    4: (100, 64, 18, 2, 26),
    5: (134, 86, 24, 2, 30),
    6: (172, 108, 16, 4, 34),
}

# GF(256) with primitive polynomial 0x11D (x^8 + x^4 + x^3 + x^2 + 1)
_GF_EXP = [0] * 512
_GF_LOG = [0] * 256
_x = 1
for _i in range(255):
    _GF_EXP[_i] = _x
    _GF_LOG[_x] = _i
    _x <<= 1
    if _x & 0x100:
        _x ^= 0x11D
for _i in range(255, 512):
    _GF_EXP[_i] = _GF_EXP[_i - 255]


def _gf_mul(a: int, b: int) -> int:
    if a == 0 or b == 0:
        return 0
    return _GF_EXP[_GF_LOG[a] + _GF_LOG[b]]


def _rs_generator(degree: int) -> list[int]:
    poly = [1]
    for i in range(degree):
        root = _GF_EXP[i]
        nxt = [0] * (len(poly) + 1)
        for j, coef in enumerate(poly):
            nxt[j] ^= coef
            nxt[j + 1] ^= _gf_mul(coef, root)
        poly = nxt
    return poly  # length degree + 1, poly[0] == 1


def _rs_remainder(data: list[int], ec_len: int) -> list[int]:
    gen = _rs_generator(ec_len)
    rem = [0] * ec_len
    for b in data:
        factor = b ^ rem[0]
        rem = rem[1:] + [0]
        if factor:
            for j in range(ec_len):
                rem[j] ^= _gf_mul(gen[j + 1], factor)
    return rem


def _format_bits_m(mask: int) -> int:
    """Compute 15-bit BCH(15,5) + 0x5412 masked format info for ECC Level M (indicator 0b00)."""
    data = mask & 0x7  # ECC M indicator = 0b00 in top 2 bits
    rem = data << 10
    for bit in range(14, 9, -1):
        if rem & (1 << bit):
            rem ^= 0x537 << (bit - 10)
    return ((data << 10) | rem) ^ 0x5412


def _mask_bit(mask: int, r: int, c: int) -> bool:
    if mask == 0:
        return (r + c) % 2 == 0
    if mask == 1:
        return r % 2 == 0
    if mask == 2:
        return c % 3 == 0
    if mask == 3:
        return (r + c) % 3 == 0
    if mask == 4:
        return ((r // 2) + (c // 3)) % 2 == 0
    if mask == 5:
        return ((r * c) % 2) + ((r * c) % 3) == 0
    if mask == 6:
        return (((r * c) % 2) + ((r * c) % 3)) % 2 == 0
    return (((r + c) % 2) + ((r * c) % 3)) % 2 == 0


def _build_base_grid(version: int, align_center: int | None) -> tuple[list[list[int]], list[list[bool]]]:
    size = 17 + 4 * version
    grid = [[0] * size for _ in range(size)]
    is_func = [[False] * size for _ in range(size)]

    def set_func(r: int, c: int, val: int):
        if 0 <= r < size and 0 <= c < size:
            grid[r][c] = val
            is_func[r][c] = True

    # 3 finder patterns + 1-module white separators
    for fr, fc in ((0, 0), (0, size - 7), (size - 7, 0)):
        for dr in range(-1, 8):
            for dc in range(-1, 8):
                r, c = fr + dr, fc + dc
                if not (0 <= r < size and 0 <= c < size):
                    continue
                if 0 <= dr <= 6 and 0 <= dc <= 6:
                    dist = max(abs(dr - 3), abs(dc - 3))
                    val = 1 if dist in (0, 1, 3) else 0
                else:
                    val = 0
                set_func(r, c, val)

    # Timing patterns
    for i in range(8, size - 8):
        val = 1 if i % 2 == 0 else 0
        set_func(6, i, val)
        set_func(i, 6, val)

    # Alignment pattern (single bottom-right center for Versions 2-6)
    if align_center is not None:
        for dr in range(-2, 3):
            for dc in range(-2, 3):
                val = 1 if max(abs(dr), abs(dc)) != 1 else 0
                set_func(align_center + dr, align_center + dc, val)

    # Reserve format info regions (filled after mask selection)
    for i in range(9):
        if i != 6:
            set_func(8, i, 0)
            set_func(i, 8, 0)
    for i in range(size - 8, size):
        set_func(8, i, 0)
    for i in range(size - 7, size):
        set_func(i, 8, 0)

    # Fixed dark module
    set_func(size - 8, 8, 1)
    return grid, is_func


def _write_format(grid: list[list[int]], fmt_bits: int) -> None:
    size = len(grid)
    # Bit 14 (MSB) .. Bit 0 (LSB)
    copy1 = [
        (8, 0), (8, 1), (8, 2), (8, 3), (8, 4), (8, 5),
        (8, 7), (8, 8), (7, 8),
        (5, 8), (4, 8), (3, 8), (2, 8), (1, 8), (0, 8),
    ]
    copy2 = [
        (size - 1, 8), (size - 2, 8), (size - 3, 8), (size - 4, 8),
        (size - 5, 8), (size - 6, 8), (size - 7, 8),
        (8, size - 8), (8, size - 7), (8, size - 6), (8, size - 5),
        (8, size - 4), (8, size - 3), (8, size - 2), (8, size - 1),
    ]
    for idx in range(15):
        bit = (fmt_bits >> (14 - idx)) & 1
        r1, c1 = copy1[idx]
        r2, c2 = copy2[idx]
        grid[r1][c1] = bit
        grid[r2][c2] = bit


def _penalty_score(grid: list[list[int]]) -> int:
    size = len(grid)
    score = 0

    # N1: 5+ consecutive same-color modules in rows & cols
    for r in range(size):
        run_c = grid[r][0]
        run_len = 1
        for c in range(1, size):
            if grid[r][c] == run_c:
                run_len += 1
            else:
                if run_len >= 5:
                    score += 3 + (run_len - 5)
                run_c = grid[r][c]
                run_len = 1
        if run_len >= 5:
            score += 3 + (run_len - 5)

    for c in range(size):
        run_c = grid[0][c]
        run_len = 1
        for r in range(1, size):
            if grid[r][c] == run_c:
                run_len += 1
            else:
                if run_len >= 5:
                    score += 3 + (run_len - 5)
                run_c = grid[r][c]
                run_len = 1
        if run_len >= 5:
            score += 3 + (run_len - 5)

    # N2: 2x2 same-color blocks
    for r in range(size - 1):
        for c in range(size - 1):
            v = grid[r][c]
            if v == grid[r][c + 1] == grid[r + 1][c] == grid[r + 1][c + 1]:
                score += 3

    # N3: finder-like patterns in rows & cols
    pat_a = (1, 0, 1, 1, 1, 0, 1, 0, 0, 0, 0)
    pat_b = (0, 0, 0, 0, 1, 0, 1, 1, 1, 0, 1)
    for r in range(size):
        row = grid[r]
        for c in range(size - 10):
            seg = tuple(row[c:c + 11])
            if seg == pat_a or seg == pat_b:
                score += 40
    for c in range(size):
        for r in range(size - 10):
            seg = tuple(grid[r + k][c] for k in range(11))
            if seg == pat_a or seg == pat_b:
                score += 40

    # N4: dark module ratio deviation from 50%
    dark = sum(sum(row) for row in grid)
    total = size * size
    pct = (dark * 100) / total
    k = int(abs(pct - 50.0) // 5)
    score += k * 10
    return score


def encode_qr_matrix(text: str) -> list[str]:
    """Encode a UTF-8 string (up to 106 bytes) into an ISO/IEC 18004 QR matrix of '0'/'1' rows."""
    payload = text.encode("utf-8")
    n = len(payload)

    version = None
    for ver in range(1, 7):
        _, data_cw, _, _, _ = _VERSION_SPECS_M[ver]
        # 4-bit mode + 8-bit length + 8*n data bits <= data_cw * 8
        if 12 + 8 * n <= data_cw * 8:
            version = ver
            break
    if version is None:
        raise ValueError(f"QR payload too long ({n} bytes; max 106 bytes for Versions 1-6 ECC-M).")

    _, data_cw, ec_per_block, num_blocks, align_center = _VERSION_SPECS_M[version]

    # Build Byte-mode data bitstream
    bits: list[int] = []
    # Mode indicator 0100 (Byte)
    bits.extend((0, 1, 0, 0))
    # 8-bit character count (Versions 1-9)
    for shift in range(7, -1, -1):
        bits.append((n >> shift) & 1)
    # Payload bytes
    for b in payload:
        for shift in range(7, -1, -1):
            bits.append((b >> shift) & 1)

    max_bits = data_cw * 8
    # Terminator (up to 4 zeros)
    bits.extend([0] * min(4, max_bits - len(bits)))
    # Pad to byte boundary
    while len(bits) % 8 != 0:
        bits.append(0)

    data_bytes = []
    for i in range(0, len(bits), 8):
        val = 0
        for b in bits[i:i + 8]:
            val = (val << 1) | b
        data_bytes.append(val)

    pad_bytes = (0xEC, 0x11)
    pi = 0
    while len(data_bytes) < data_cw:
        data_bytes.append(pad_bytes[pi & 1])
        pi += 1

    # Split into equal blocks & compute Reed-Solomon ECC
    block_len = data_cw // num_blocks
    data_blocks = [data_bytes[i * block_len:(i + 1) * block_len] for i in range(num_blocks)]
    ec_blocks = [_rs_remainder(blk, ec_per_block) for blk in data_blocks]

    # Interleave codewords
    codewords: list[int] = []
    for i in range(block_len):
        for blk in data_blocks:
            codewords.append(blk[i])
    for i in range(ec_per_block):
        for ec in ec_blocks:
            codewords.append(ec[i])

    # Expand to final bit sequence (plus remainder 0 bits filled implicitly)
    final_bits: list[int] = []
    for cw in codewords:
        for shift in range(7, -1, -1):
            final_bits.append((cw >> shift) & 1)

    # Build base grid and place data in upward/downward 2-column zig-zag
    base_grid, is_func = _build_base_grid(version, align_center)
    size = len(base_grid)
    bit_idx = 0
    upward = True
    col = size - 1
    while col > 0:
        if col == 6:
            col -= 1
        row_iter = range(size - 1, -1, -1) if upward else range(size)
        for r in row_iter:
            for c in (col, col - 1):
                if not is_func[r][c]:
                    b = final_bits[bit_idx] if bit_idx < len(final_bits) else 0
                    base_grid[r][c] = b
                    bit_idx += 1
        upward = not upward
        col -= 2

    # Evaluate all 8 mask patterns and select the lowest-penalty one
    best_grid = None
    best_score = None
    for mask in range(8):
        cand = [row[:] for row in base_grid]
        for r in range(size):
            for c in range(size):
                if not is_func[r][c] and _mask_bit(mask, r, c):
                    cand[r][c] ^= 1
        _write_format(cand, _format_bits_m(mask))
        sc = _penalty_score(cand)
        if best_score is None or sc < best_score:
            best_score = sc
            best_grid = cand

    return ["".join("1" if v else "0" for v in row) for row in best_grid]
