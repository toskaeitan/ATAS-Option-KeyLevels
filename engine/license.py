#!/usr/bin/env python3
"""Licences for the ATAS indicator "CR option key levels": issue, verify, revoke.

A licence is `CR1.<payload>.<signature>`: base64url JSON payload and an ECDSA P-256 / SHA-256 signature
(raw r||s) over the ASCII text `CR1.<payload>`. The indicator verifies it with the embedded public key
and sends it to the engine, which verifies it again before serving any level.

Payload: id, name, exp (YYYY-MM-DD, last valid UTC day), live (may read the current session),
machine (optional: the machine code the indicator shows; the licence then works on that machine only).

The private key stays outside the repository (default: ~/.local/share/atas-option-keylevels/issuer/).
No third-party package: the curve arithmetic below is used for a handful of signatures on the owner's
machine and for verification, never in a setting where timing matters.
"""
from __future__ import annotations

import argparse
import base64
from datetime import datetime, timezone
import hashlib
import hmac
import json
import os
from pathlib import Path
import secrets
import sys

P = 0xFFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF
N = 0xFFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551
A = P - 3
B = 0x5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B
G = (0x6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296,
     0x4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5)
PREFIX = "CR1"
DEFAULT_DIR = Path(os.environ.get("ATAS_OPTION_ISSUER_DIR", Path.home() / ".local/share/atas-option-keylevels/issuer"))


def _add(p, q):
    if p is None:
        return q
    if q is None:
        return p
    if p[0] == q[0]:
        if (p[1] + q[1]) % P == 0:
            return None
        m = (3 * p[0] * p[0] + A) * pow(2 * p[1], -1, P) % P
    else:
        m = (q[1] - p[1]) * pow(q[0] - p[0], -1, P) % P
    x = (m * m - p[0] - q[0]) % P
    return x, (m * (p[0] - x) - p[1]) % P


def _mul(k: int, point):
    out = None
    while k:
        if k & 1:
            out = _add(out, point)
        point = _add(point, point)
        k >>= 1
    return out


def _b64(raw: bytes) -> str:
    return base64.urlsafe_b64encode(raw).rstrip(b"=").decode()


def _unb64(text: str) -> bytes:
    return base64.urlsafe_b64decode(text + "=" * (-len(text) % 4))


def _digest(message: bytes) -> int:
    return int.from_bytes(hashlib.sha256(message).digest(), "big")


def keygen() -> tuple[int, tuple[int, int]]:
    d = secrets.randbelow(N - 1) + 1
    return d, _mul(d, G)


def sign(d: int, message: bytes) -> bytes:
    z = _digest(message)
    counter = 0
    while True:
        # Deterministic nonce from the key and the message; the counter only moves on a degenerate value.
        k = int.from_bytes(hmac.new(d.to_bytes(32, "big"), hashlib.sha256(message).digest() + bytes([counter]), hashlib.sha512).digest(), "big") % N
        counter += 1
        if k == 0:
            continue
        r = _mul(k, G)[0] % N
        s = pow(k, -1, N) * (z + r * d) % N
        if r and s:
            return r.to_bytes(32, "big") + s.to_bytes(32, "big")


def verify_signature(public: tuple[int, int], message: bytes, signature: bytes) -> bool:
    if len(signature) != 64:
        return False
    r, s = int.from_bytes(signature[:32], "big"), int.from_bytes(signature[32:], "big")
    if not (0 < r < N and 0 < s < N):
        return False
    x, y = public
    if (y * y - (x * x * x + A * x + B)) % P != 0:
        return False
    w = pow(s, -1, N)
    point = _add(_mul(_digest(message) * w % N, G), _mul(r * w % N, public))
    return point is not None and point[0] % N == r


def issue(d: int, payload: dict) -> str:
    body = f"{PREFIX}.{_b64(json.dumps(payload, separators=(',', ':'), ensure_ascii=False).encode())}"
    return f"{body}.{_b64(sign(d, body.encode()))}"


def check(token: str, public: tuple[int, int], revoked: set[str] = frozenset(), today: str | None = None) -> tuple[dict | None, str]:
    """(payload, "") for a licence that is valid today, otherwise (None, reason)."""
    parts = (token or "").strip().split(".")
    if len(parts) != 3 or parts[0] != PREFIX:
        return None, "许可格式无效"
    try:
        signature = _unb64(parts[2])
        payload = json.loads(_unb64(parts[1]))
    except Exception:
        return None, "许可格式无效"
    if not verify_signature(public, f"{parts[0]}.{parts[1]}".encode(), signature) or not isinstance(payload, dict):
        return None, "许可签名无效"
    if str(payload.get("id", "")) in revoked:
        return None, "许可已吊销"
    today = today or datetime.now(timezone.utc).strftime("%Y-%m-%d")
    if str(payload.get("exp", "")) < today:
        return None, f"许可已于 {payload.get('exp')} 到期"
    return payload, ""


def load_public(path: Path) -> tuple[int, int]:
    body = json.loads(path.read_text())
    return int(body["x"], 16), int(body["y"], 16)


def load_revoked(path: Path) -> set[str]:
    if not path.exists():
        return set()
    return {line.split("#")[0].strip() for line in path.read_text().splitlines() if line.split("#")[0].strip()}


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--dir", type=Path, default=DEFAULT_DIR, help="holds private.json (never commit), public.json, revoked.txt, issued.jsonl")
    sub = p.add_subparsers(dest="cmd", required=True)
    sub.add_parser("keygen", help="create the key pair once")
    i = sub.add_parser("issue", help="print a new licence")
    i.add_argument("--name", required=True)
    i.add_argument("--exp", required=True, help="YYYY-MM-DD, last valid day")
    i.add_argument("--machine", default="", help="machine code shown by the indicator; empty = any machine")
    i.add_argument("--no-live", action="store_true", help="history only")
    v = sub.add_parser("verify", help="check a licence")
    v.add_argument("token")
    r = sub.add_parser("revoke", help="add a licence id to revoked.txt")
    r.add_argument("id")
    a = p.parse_args()
    private, public = a.dir / "private.json", a.dir / "public.json"
    if a.cmd == "keygen":
        if private.exists():
            print(f"key pair already exists in {a.dir}; a new one would invalidate every issued licence", file=sys.stderr)
            return 1
        a.dir.mkdir(parents=True, exist_ok=True)
        d, q = keygen()
        fd = os.open(private, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, "w") as f:
            json.dump({"d": f"{d:064x}"}, f)
        public.write_text(json.dumps({"curve": "P-256", "x": f"{q[0]:064x}", "y": f"{q[1]:064x}"}, indent=1))
        print(public.read_text())
        return 0
    if a.cmd == "issue":
        datetime.strptime(a.exp, "%Y-%m-%d")
        payload = {"id": secrets.token_hex(6), "name": a.name, "exp": a.exp, "live": not a.no_live}
        if a.machine:
            payload["machine"] = a.machine.strip().upper()
        token = issue(int(json.loads(private.read_text())["d"], 16), payload)
        with (a.dir / "issued.jsonl").open("a") as f:
            f.write(json.dumps({**payload, "issued": datetime.now(timezone.utc).isoformat(timespec="seconds")}, ensure_ascii=False) + "\n")
        print(token)
        return 0
    if a.cmd == "verify":
        payload, reason = check(a.token, load_public(public), load_revoked(a.dir / "revoked.txt"))
        print(json.dumps(payload, ensure_ascii=False) if payload else reason)
        return 0 if payload else 1
    with (a.dir / "revoked.txt").open("a") as f:
        f.write(a.id.strip() + "\n")
    print(f"revoked {a.id}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
