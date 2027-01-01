"""Export strictly local LPIPS-Alex v0.1 parameters into LPGS's data-only format.

Python is needed once for conversion. The GE and Quality inference paths use .NET only.
This script has no download step. Obtain the original weights under their upstream terms.
"""
import argparse
import hashlib
import importlib.util
from pathlib import Path

import torch


def tensor_map(path, expected):
    path = Path(path)
    if not path.is_file():
        raise SystemExit(f"Local weights missing: {path}. See README.md.")
    with path.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != expected:
            raise SystemExit(f"Unexpected weights: {path}")
        stream.seek(0)
        return torch.load(stream, map_location="cpu", weights_only=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--backbone", type=Path, default=Path(torch.hub.get_dir()) / "checkpoints" / "alexnet-owt-7be5be79.pth")
    parser.add_argument("--linear", type=Path)
    args = parser.parse_args()
    if args.linear is None:
        spec = importlib.util.find_spec("lpips")
        if not spec or not spec.origin:
            parser.error("Install lpips==0.1.4 or pass --linear POINTWISE_WEIGHTS.pth")
        args.linear = Path(spec.origin).parent / "weights" / "v0.1" / "alex.pth"
    net = tensor_map(args.backbone, "7be5be791159472b1fbf3c69796f7cb30dca7ad8466c2df70058c37116cdee02")
    heads = tensor_map(args.linear, "df73285e35b22355a2df87cdb6b70b343713b667eddbda73e1977e0c860835c0")
    data = bytearray(b"LPGS-LPIPS01-ALEX\n")
    for index, layer in enumerate((0, 3, 6, 8, 10)):
        kernel = net[f"features.{layer}.weight"].permute(2, 3, 1, 0)
        for t in [kernel, net[f"features.{layer}.bias"], heads[f"lin{index}.model.1.weight"]]:
            data.extend(t.detach().numpy().astype("<f4", copy=False).tobytes(order="C"))
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("xb") as stream:
        stream.write(data)
    print(f"Wrote {len(data)} bytes, SHA256 {hashlib.sha256(data).hexdigest()}")


if __name__ == "__main__":
    main()
