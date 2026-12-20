#!/usr/bin/env python3
"""Prepare pinned public Host protocol packages outside this repository's source graph."""
import argparse,json,os,subprocess,hashlib,sys,tempfile
from pathlib import Path
from verify_host_references import verify
root=Path(__file__).resolve().parents[1]
spec=json.loads((root/'eng/references/nexacl.json').read_text())
parser=argparse.ArgumentParser();parser.add_argument('--source',type=Path);parser.add_argument('--dotnet',default='dotnet');args=parser.parse_args()
verify(root)
checkout=Path.home()/'.cache/nexa-references'/spec['commit']
feed=root/'artifacts/references/nexacl-feed'
manifest=feed/'feed-manifest.json'
if manifest.exists():
 data=json.loads(manifest.read_text())
 if data['source_commit']==spec['commit'] and data['version']==spec['packagesVersion'] and data['packages'] and all((feed/p['file']).is_file() and hashlib.sha256((feed/p['file']).read_bytes()).hexdigest()==p['sha256'] for p in data['packages']):
  print(feed);raise SystemExit(0)
checkout.parent.mkdir(parents=True,exist_ok=True)
# Fetch just the pinned public Host tree, including long paths on Windows.
git = ['git', '-c', 'core.longpaths=true', '-c', 'core.autocrlf=false', '-c', 'core.eol=lf']
if not checkout.exists():
    source = str(args.source.resolve()) if args.source else spec['repository']
    with tempfile.TemporaryDirectory(dir=checkout.parent) as work:
        stage = Path(work) / 'host'
        subprocess.run([*git, 'init', '--quiet', '--object-format=sha256', str(stage)], check=True)
        subprocess.run([*git, 'fetch', '--no-tags', '--depth=1', source, spec['commit']], cwd=stage, check=True)
        subprocess.run([*git, 'checkout', '--detach', spec['commit']], cwd=stage, check=True)
        stage.rename(checkout)
actual = subprocess.check_output([*git, 'rev-parse', 'HEAD', 'HEAD^{tree}'], cwd=checkout, text=True).splitlines()
if actual != [spec['commit'], spec['tree']]:
    raise SystemExit('Host reference does not match lock.')
if subprocess.check_output([*git, 'status', '--porcelain', '--untracked-files=no'], cwd=checkout):
    raise SystemExit('Incomplete or modified Host checkout. Check the source cache before retrying.')
environment=os.environ.copy()
if args.dotnet!='dotnet':environment['PATH']=str(Path(args.dotnet).resolve().parent)+os.pathsep+environment.get('PATH','')
# The pinned Host revision may allow SDK feature/patch roll-forward even though
# its package manifest requires exact compiler bytes. New runner images must not
# silently choose a newer SDK. Override SDK selection only for this build and
# restore the pinned source file even when the build fails.
selection=checkout/'global.json'
original=selection.read_bytes() if selection.exists() else None
package_spec=json.loads((checkout/'eng/packages/manifest.json').read_text())
if package_spec['version']!=spec['packagesVersion']:raise SystemExit('Host package version does not match lock.')
try:
 selection.write_text(json.dumps({'sdk':{'version':package_spec['sdk'],'rollForward':'disable','allowPrerelease':False}})+'\n')
 subprocess.run([sys.executable,'eng/packages/build.py','--output',str(feed)],cwd=checkout,env=environment,check=True)
finally:
 if original is None:selection.unlink(missing_ok=True)
 else:selection.write_bytes(original)
print(feed)
