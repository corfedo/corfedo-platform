"""Check that an engine image and the compiled engine binding match the pinned engine release."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import xml.etree.ElementTree as ET
import zipfile


def pinned_version(root):
    pins = ET.parse(root / 'Directory.Packages.props')
    reference = pins.find(".//PackageVersion[@Include='Corfedo.Engine.Protocol']")
    version = pins.findtext('.//CorfedoEngineRelease')
    if not version or reference is None or reference.get('Version') != '[$(CorfedoEngineRelease)]':
        raise RuntimeError('Corfedo.Engine.Protocol must be pinned exactly to CorfedoEngineRelease.')
    return version


# The restored package is the one packages.lock.json records by content hash; its nuspec names the engine source revision.
def package_revision(root, version):
    packages = Path(os.environ.get('NUGET_PACKAGES', str(Path.home() / '.nuget/packages')))
    package = packages / 'corfedo.engine.protocol' / version / f'corfedo.engine.protocol.{version}.nupkg'
    with zipfile.ZipFile(package) as archive:
        binding = archive.read('lib/netstandard2.0/Corfedo.Engine.Protocol.dll')
        metadata = ET.fromstring(archive.read('Corfedo.Engine.Protocol.nuspec'))
    revision = next(element for element in metadata.iter() if element.tag.endswith('repository')).get('commit')
    compiled = root / 'tests/Corfedo.Features.Tests/bin/Debug/net10.0/Corfedo.Engine.Protocol.dll'
    if compiled.read_bytes() != binding:
        raise RuntimeError('Build the Features tests with the pinned engine package first.')
    return revision


def verify_image(reference, version, revision):
    inspection = json.loads(subprocess.check_output(['docker', 'image', 'inspect', reference], text=True))[0]
    labels = inspection['Config']['Labels'] or {}
    if labels.get('org.opencontainers.image.revision') != revision or labels.get('org.opencontainers.image.version') != version:
        raise RuntimeError(f'Engine image is not engine {version} at {revision}.')
    return {'version': version, 'source_revision': revision, 'image': reference, 'image_id': inspection['Id'],
            'os': inspection['Os'], 'architecture': inspection['Architecture']}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('image', help='local engine image reference')
    parser.add_argument('--version', help='engine release; defaults to CorfedoEngineRelease in Directory.Packages.props')
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    version = args.version or pinned_version(root)
    print(json.dumps(verify_image(args.image, version, package_revision(root, version)), indent=2))


if __name__ == '__main__':
    main()
