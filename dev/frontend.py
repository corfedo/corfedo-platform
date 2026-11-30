"""Pinned browser toolchain confined to the platform workspace."""
import hashlib
import json
import os
from pathlib import Path
import platform
import subprocess
import tarfile
import tempfile


CLIENT = 'src/Corfedo.Channel.Web/client'


def node_directory(root: Path) -> Path:
    release = json.loads((root / 'dev/node-release.json').read_text())
    machine = {'arm64': 'arm64', 'aarch64': 'arm64', 'x86_64': 'x64', 'AMD64': 'x64'}.get(platform.machine())
    target = platform.system().lower() + '-' + str(machine)
    artifact = release['archives'].get(target)
    if artifact is None:
        raise RuntimeError('The pinned browser toolchain supports macOS/Linux on ARM64 or x64.')
    name = f"node-v{release['version']}-{target}"
    tools = root / '.local/tools'
    tools.mkdir(parents=True, exist_ok=True)
    destination = tools / name
    if not destination.exists():
        with tempfile.TemporaryDirectory(prefix='node-install-', dir=tools) as temporary:
            archive = Path(temporary) / ('node.' + artifact['extension'])
            subprocess.run(['curl', '--fail', '--silent', '--show-error', '--connect-timeout', '10', '--max-time', '180',
                            f"https://nodejs.org/dist/v{release['version']}/{name}.{artifact['extension']}", '-o', str(archive)], check=True)
            if hashlib.sha256(archive.read_bytes()).hexdigest() != artifact['sha256']:
                raise RuntimeError('Node archive checksum does not match the pinned official release.')
            with tarfile.open(archive) as contents:
                contents.extractall(temporary, filter='data')
            (Path(temporary) / name).rename(destination)
    version = subprocess.check_output([str(destination / 'bin/node'), '--version'], text=True, timeout=10).strip()
    if version != 'v' + release['version']:
        raise RuntimeError('Project-local Node does not match the pinned version.')
    return destination


def run(root: Path, command: str, arguments: list[str]):
    directory = node_directory(root)
    environment = dict(os.environ, PATH=str(directory / 'bin') + os.pathsep + os.environ.get('PATH', ''),
                       npm_config_cache=str(root / '.local/npm-cache'), npm_config_update_notifier='false')
    executable = [str(directory / 'bin/node')]
    if command == 'npm': executable.append(str(directory / 'lib/node_modules/npm/bin/npm-cli.js'))
    subprocess.run([*executable, *arguments], cwd=root / CLIENT, env=environment, check=True)


def verify(root: Path):
    manifest = json.loads((root / CLIENT / 'assets-manifest.json').read_text())
    for entry in manifest['files']:
        source = (root / entry['path']).resolve()
        if not source.is_relative_to(root / CLIENT) or hashlib.sha256(source.read_bytes()).hexdigest() != entry['sha256']:
            raise RuntimeError('Tracked branding input differs from its asset manifest.')
    for arguments in [['ci'], ['run', 'build'], ['test']]: run(root, 'npm', arguments)


def contract(root: Path, check: bool):
    command = ['dotnet', 'src/Corfedo.Host/bin/Debug/net10.0/Corfedo.Host.dll', 'describe-web-api', '--output']
    if not check:
        subprocess.run(command + [f'{CLIENT}/openapi/web-api.json'], cwd=root, check=True)
        run(root, 'npm', ['run', 'generate'])
        return
    with tempfile.TemporaryDirectory(prefix='web-api-contract-', dir=root / '.local') as temporary:
        directory = Path(temporary)
        schema = directory / 'web-api.json'
        generated = directory / 'generated'
        subprocess.run(command + [str(schema)], cwd=root, check=True)
        run(root, 'npm', ['run', 'generate', '--', '-i', str(schema), '-o', str(generated)])
        def contents(path):
            return {str(file.relative_to(path)): file.read_bytes() for file in path.rglob('*') if file.is_file()}
        if schema.read_bytes() != (root / CLIENT / 'openapi/web-api.json').read_bytes() or contents(generated) != contents(root / CLIENT / 'src/api/generated'):
            raise RuntimeError('Browser contracts are stale. Run ./dev/run web-api:generate and review the changes.')
    print('Web API schema and generated browser client match the implemented routes.')
