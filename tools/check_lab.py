"""Check the two isolated OpenXR lab fixtures after --xr-test and --lab."""
import json
from pathlib import Path
from sys import argv
from PIL import Image

for name in ("lab","lab-split"):
    folder=Path(argv[1])/name
    latest=max(folder.glob("analysis-*/report.json"),key=lambda p:p.stat().st_mtime)
    stats=json.loads(latest.read_text())
    meta=json.loads((folder/"sample.json").read_text())
    assert [item["Kind"] for item in meta["Layers"]]==["Projection","Quad"]
    with Image.open(folder/"reference.png") as a, Image.open(latest.parent/"replay.png") as b:
        assert a.size==b.size==(640,360)
        assert a.convert("RGB").tobytes()==b.convert("RGB").tobytes(), "replay mismatch"
    assert stats["DisagreementPixels"]==0 if name=="lab" else stats["DisagreementPixels"]>0
    assert stats["DepthEdgePixels"]==(0 if name=="lab" else 360)
    print("PASS",name,"exact RGB replay, composition metadata, edge and disagreement maps")
