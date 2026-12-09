"""Convert an isolated pip resolution report to a Windows wheel lock."""
import json
import re
import sys
from urllib.parse import urlsplit


def locked_requirements(report):
    packages = {}
    for package in report["install"]:
        metadata, archive = package["metadata"], package["download_info"]
        name = re.sub(r"[-_.]+", "-", metadata["name"]).lower()
        version = metadata["version"]
        digest = archive["archive_info"]["hashes"]["sha256"]
        url = urlsplit(archive["url"])
        if (not re.fullmatch(r"[a-z0-9-]+", name)
                or not re.fullmatch(r"[a-zA-Z0-9.+!_-]+", version)
                or not re.fullmatch(r"[a-f0-9]{64}", digest)
                or url.scheme != "https" or url.hostname != "files.pythonhosted.org"
                or not url.path.endswith(".whl") or name in packages):
            raise ValueError("USB dependency resolution must provide one hashed PyPI wheel per package")
        packages[name] = f"{name}=={version} --hash=sha256:{digest}"
    if not packages:
        raise ValueError("Empty USB dependency resolution")
    return "\n".join(packages[name] for name in sorted(packages)) + "\n"


if __name__ == "__main__":
    with open(sys.argv[1], encoding="utf-8-sig") as report:
        lock = locked_requirements(json.load(report))
    with open(sys.argv[2], "x", encoding="ascii", newline="\n") as output:
        output.write(lock)
