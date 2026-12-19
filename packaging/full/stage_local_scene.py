"""Stage only reviewed local-scene assets and freshly acquired OCR wheels.

Never include lab samples, observations, logs, caches or machine bindings.
The reviewed binding is a build input only; paths are generated on recipients.
"""
from pathlib import Path
import argparse
import hashlib
import json
import shutil
import subprocess
import email


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def ensure_python_dlls(payload: Path):
    """Windows loads Python's import DLLs before pyvenv.cfg can be read.

    uv may copy the full Python executable rather than a venv redirector. Its
    DLLs therefore must accompany that executable; a publisher's PATH can hide
    the omission. Only redistribute files from this same staged interpreter.
    """
    payload = payload.resolve(strict=True)
    base = payload / 'python-base'
    scripts = payload / 'ocr/.venv/Scripts'
    copied = []
    for source in sorted([*base.glob('python*.dll'), *base.glob('vcruntime*.dll')]):
        target = scripts / source.name
        if source.is_symlink() or not source.resolve().is_relative_to(payload) or not target.resolve().is_relative_to(payload):
            raise ValueError('python_loader_scope')
        shutil.copyfile(source, target)
        copied.append({'path': target.relative_to(payload).as_posix(), 'sha256': sha(target)})
    if not any(item['path'].endswith(('python310.dll', 'python311.dll', 'python312.dll', 'python313.dll')) for item in copied):
        raise ValueError('python_loader_dll_missing')
    return copied


def main():
    p = argparse.ArgumentParser()
    for name in ('assets', 'binding', 'python', 'uv', 'output'):
        p.add_argument('--' + name, type=Path, required=True)
    a = p.parse_args()
    out = a.output.resolve()
    if out.exists():
        raise ValueError('fresh_output_required')
    out.mkdir(parents=True)
    payload = out / 'payload'
    payload.mkdir()
    for name in ('LFM-LICENSE.txt', 'llama.cpp-LICENSE.txt'):
        target = payload / 'licenses' / name
        target.parent.mkdir(exist_ok=True)
        shutil.copyfile(a.assets / 'licenses' / name, target)
    binding = json.loads(a.binding.read_text(encoding='utf-8-sig'))
    files = binding['files']
    for relative, expected in files.items():
        rel = Path(relative)
        if rel.is_absolute() or '..' in rel.parts or not relative.startswith(('models/', 'ocr/models/', 'runtime/vulkan/')):
            raise ValueError('asset_scope')
        source = a.assets / rel
        if source.is_symlink() or sha(source) != expected:
            raise ValueError('asset_changed:' + relative)
        target = payload / rel
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, target)
    base = payload / 'python-base'
    shutil.copytree(a.python.parent, base, ignore=shutil.ignore_patterns('__pycache__', '*.pyc', 'Scripts', 'site-packages'))
    # Only read package name/version metadata from the reviewed OCR interpreter.
    requirements = []
    for metadata in sorted((a.assets / 'ocr/.venv/Lib/site-packages').glob('*.dist-info/METADATA')):
        entry = email.message_from_bytes(metadata.read_bytes())
        requirements.append(entry['Name'] + '==' + entry['Version'])
    lock = out / 'requirements.txt'
    lock.write_text('\n'.join(requirements) + '\n', encoding='utf-8')
    wheels = out / 'wheels'
    subprocess.run([str(a.python), '-I', '-B', '-m', 'pip', 'download', '--disable-pip-version-check',
                    '--only-binary=:all:', '--no-deps', '--index-url', 'https://pypi.org/simple',
                    '-r', str(lock), '-d', str(wheels)], check=True)
    environment = payload / 'ocr/.venv'
    subprocess.run([str(a.uv), 'venv', '--relocatable', '--no-python-downloads', '--python', str(base / 'python.exe'), str(environment)], check=True)
    subprocess.run([str(a.uv), 'pip', 'sync', '--no-index', '--find-links', str(wheels),
                    '--python', str(environment / 'Scripts/python.exe'), '--link-mode', 'copy', str(lock)], check=True)
    subprocess.run([str(environment / 'Scripts/python.exe'), '-I', '-B', '-c',
                    "import paddleocr,onnxruntime,numpy,PIL; print('OCR imports: PASS')"], check=True)
    # Remove generated absolute-path metadata from this owned, fresh output only.
    for path in sorted(payload.rglob('*'), key=lambda x: len(x.parts), reverse=True):
        if not path.resolve().is_relative_to(out):
            raise ValueError('stage_escape')
        if path.is_file() and (path.suffix == '.pyc' or path.name in ('direct_url.json', 'uv_cache.json')):
            path.unlink()
        elif path.is_dir() and path.name == '__pycache__':
            shutil.rmtree(path)
    (environment / 'pyvenv.cfg').unlink()
    # Console launchers embed publisher paths and are not used by the worker.
    for path in (environment / 'Scripts').iterdir():
        if path.name.lower() not in ('python.exe', 'pythonw.exe'):
            if not path.resolve().is_relative_to(out):
                raise ValueError('stage_escape')
            if path.is_file():
                path.unlink()
    loader_dlls = ensure_python_dlls(payload)
    template = {'schemaVersion': 'lilith-local-scene-assets/v1', 'files': files,
                'pythonSha256': sha(environment / 'Scripts/python.exe')}
    (payload / 'local-scene-package.json').write_text(json.dumps(template, indent=2) + '\n', encoding='utf-8')
    acquisitions = [{'file': x.name, 'bytes': x.stat().st_size, 'sha256': sha(x)} for x in sorted(wheels.iterdir())]
    (out / 'build-receipt.json').write_text(json.dumps({'schema': 1, 'ocrPackages': requirements, 'wheels': acquisitions,
        'assets': files, 'pythonLoaderDlls': loader_dlls, 'status': 'StagedRelocationPending'}, indent=2) + '\n', encoding='utf-8')
    print(json.dumps({'status': 'StagedRelocationPending', 'files': sum(x.is_file() for x in payload.rglob('*'))}))


if __name__ == '__main__':
    main()
