"""Central package versions read from Directory.Packages.props, for legal tests."""

import xml.etree.ElementTree as ElementTree
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
PACKAGES = ROOT / "Directory.Packages.props"


def package_version(package_id, path=PACKAGES):
    for element in ElementTree.parse(path).getroot().iter("PackageVersion"):
        if element.get("Include") == package_id:
            return element.get("Version")
    raise LookupError(f"{package_id} is not pinned in {Path(path).name}")
