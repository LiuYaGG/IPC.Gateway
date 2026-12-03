"""Build a gateway offline Excel MCP package for the current Python platform."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import subprocess
import sys
from tempfile import TemporaryDirectory
from zipfile import ZipFile


def sha256(path):
    with path.open("rb") as file:
        return hashlib.file_digest(file, "sha256").hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, help="Destination for the offline ZIP")
    args = parser.parse_args()
    if sys.implementation.name != "cpython" or not (3, 11) <= sys.version_info[:2] <= (3, 14):
        parser.error("Use CPython 3.11–3.14 with pip on a machine that matches the target host.")
    operating_system = {"win32": "win", "linux": "linux"}.get(sys.platform)
    machine = platform.machine().lower()
    architecture = {
        "x86_64": "x64", "amd64": "x64", "aarch64": "arm64", "arm64": "arm64",
        "i386": "x86", "i686": "x86", "x86": "x86",
    }.get(machine)
    if architecture == "x64" and sys.maxsize <= 2**32:
        architecture = "x86"
    if not operating_system or not architecture:
        parser.error("Use a supported Windows or Linux host.")

    repository = Path(__file__).resolve().parents[2]
    constraints = repository / "src/IPC.Gateway.WebHost/GatewayAiMcpPackages.requirements.txt"
    order = constraints.read_text(encoding="utf-8").splitlines()
    package = "excel-mcp-server"
    requirement = next(line for line in order if line.startswith(package + "=="))
    version = requirement.split("==", 1)[1]
    publisher_hash = next(line.split("=", 1)[1] for line in order if line.startswith("# excel-wheel-sha256="))
    python_abi = f"cp{sys.version_info.major}{sys.version_info.minor}"
    output = (args.output or repository / "artifacts/mcp" /
              f"{package}-{version}-{operating_system}-{architecture}-{python_abi}.zip").resolve()
    receipt = output.with_name(output.name + ".sha256")
    if output.suffix.lower() != ".zip" or output.exists() or receipt.exists():
        parser.error("Choose a new ZIP destination.")
    output.parent.mkdir(parents=True, exist_ok=True)

    with TemporaryDirectory(dir=output.parent, prefix=".mcp-bundle-") as temp:
        stage = Path(temp)
        wheelhouse = stage / "wheels"
        wheelhouse.mkdir()
        env = {name: os.environ[name] for name in ("SYSTEMROOT", "WINDIR", "LANG", "LC_ALL") if name in os.environ}
        env.update(TEMP=temp, TMP=temp, TMPDIR=temp, PIP_CONFIG_FILE=os.devnull)
        subprocess.run([
            sys.executable, "-I", "-m", "pip", "--isolated", "--disable-pip-version-check", "download",
            "--only-binary=:all:", "--no-cache-dir", "--no-input", "--retries", "2", "--timeout", "15",
            "--index-url", "https://pypi.org/simple", "--dest", str(wheelhouse),
            "--constraint", str(constraints), requirement,
        ], check=True, env=env, timeout=300)
        wheels = {wheel.name: sha256(wheel) for wheel in sorted(wheelhouse.glob("*.whl"))}
        exact_wheel = f"excel_mcp_server-{version}-py3-none-any.whl"
        if wheels.get(exact_wheel) != publisher_hash:
            raise SystemExit("Excel MCP Server wheel failed publisher checksum validation.")
        archive_path = stage / "bundle.zip"
        with ZipFile(archive_path, "w") as archive:
            archive.writestr("bundle.json", json.dumps({"id": package, "version": version, "wheels": wheels}))
            for wheel in wheels:
                archive.write(wheelhouse / wheel, wheel)
        digest = sha256(archive_path)
        with output.open("xb") as target, archive_path.open("rb") as source:
            while block := source.read(1024 * 1024):
                target.write(block)
        with receipt.open("x", encoding="utf-8") as file:
            file.write(f"{digest}  {output.name}\n")
    print(f"{digest}  {output}")


if __name__ == "__main__":
    main()
