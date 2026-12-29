"""Opt-in TLS/mTLS, file-watcher and ACME-volume acceptance for actual images."""
import io
import json
import os
from pathlib import Path
import ssl
import subprocess
import tarfile
import tempfile
import time
import unittest
import urllib.error
import urllib.request
import uuid

PYTHON_IMAGE = 'python:3.14.5-alpine3.22@sha256:6b91e66ab2a880ce9ca5a1b91c70f45963ff71ff68268df056336e1a657d5efd'
SERVER = '''import http.server, ssl
class Handler(http.server.BaseHTTPRequestHandler):
 def do_GET(self):
  self.send_response(200); self.end_headers()
  self.wfile.write(('verified-client=' + str(self.connection.getpeercert()['subject']) + ' path=' + self.path).encode())
 def log_message(self,*args): pass
server=http.server.HTTPServer(('0.0.0.0',9443),Handler)
tls=ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
tls.load_cert_chain('/fixtures/upstream.crt','/fixtures/upstream.key')
tls.load_verify_locations('/fixtures/ca.crt'); tls.verify_mode=ssl.CERT_REQUIRED
server.socket=tls.wrap_socket(server.socket,server_side=True); server.serve_forever()
'''


def run(args, **kwargs):
    return subprocess.run(args, check=True, capture_output=True, timeout=90, **kwargs).stdout.decode()


@unittest.skipUnless(os.environ.get('OPENPARROT_TRAEFIK_TEST_IMAGES'),
                     'Set OPENPARROT_TRAEFIK_TEST_IMAGES to an architecture/image JSON object for Docker acceptance')
class TraefikRuntimeTests(unittest.TestCase):
    def certificates(self, root):
        run(['openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
             '-addext', 'basicConstraints=critical,CA:TRUE', '-addext', 'keyUsage=critical,keyCertSign,cRLSign',
             '-subj', '/CN=Local Traefik Test CA', '-keyout', str(root / 'ca.key'), '-out', str(root / 'ca.crt')])
        for name in ('upstream', 'gateway', 'traefik-client', 'renewed-client'):
            run(['openssl', 'req', '-newkey', 'rsa:2048', '-nodes', '-subj', '/CN=' + name,
                 '-keyout', str(root / (name + '.key')), '-out', str(root / (name + '.csr'))])
            extension = root / (name + '.ext')
            extension.write_text('subjectAltName=DNS:' + name + '\n'
                                 'basicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature,keyEncipherment\n'
                                 'authorityKeyIdentifier=keyid,issuer\nextendedKeyUsage='
                                 + ('clientAuth' if name.endswith('-client') else 'serverAuth') + '\n')
            run(['openssl', 'x509', '-req', '-in', str(root / (name + '.csr')), '-CA', str(root / 'ca.crt'),
                 '-CAkey', str(root / 'ca.key'), '-CAcreateserial', '-days', '1', '-extfile', str(extension),
                 '-out', str(root / (name + '.crt'))])
            (root / (name + '.key')).chmod(0o444)  # Disposable test keys only, inside a private temporary directory.

    def configuration(self, root, prefix, client=True, pair='traefik-client'):
        certificate = '''      certificates:
        - certFile: /fixtures/traefik-client.crt
          keyFile: /fixtures/traefik-client.key
''' if client else ''
        content = '''tls:
  certificates:
    - certFile: /fixtures/gateway.crt
      keyFile: /fixtures/gateway.key
http:
  routers:
    test:
      rule: PathPrefix(`PREFIX`)
      service: test
      entryPoints: [websecure]
      tls: {}
  services:
    test:
      loadBalancer:
        serversTransport: mesh
        servers:
          - url: https://upstream:9443
  serversTransports:
    mesh:
      rootCAs: [/fixtures/ca.crt]
CERTIFICATE'''.replace('PREFIX', prefix).replace('CERTIFICATE', certificate.replace('traefik-client', pair))
        target = root / 'dynamic/config.yml'
        temporary = target.with_suffix('.tmp')
        temporary.write_text(content)
        temporary.replace(target)
        return content

    def sync_fixtures_volume(self, root, fixtures_vol):
        buf = io.BytesIO()
        with tarfile.open(fileobj=buf, mode='w') as tf:
            for item in sorted(root.rglob('*')):
                tf.add(item, arcname=item.relative_to(root).as_posix())
        run(['docker', 'run', '-i', '--rm', '--network=none',
             '--mount', f'type=volume,src={fixtures_vol},dst=/fixtures', PYTHON_IMAGE, 'python3', '-c',
             "import io,sys,tarfile; data=sys.stdin.buffer.read(); "
             "tarfile.open(fileobj=io.BytesIO(data)).extractall('/fixtures')"],
            input=buf.getvalue())

    def write_volume_config(self, fixtures_vol, content):
        run(['docker', 'run', '-i', '--rm', '--network=none',
             '--mount', f'type=volume,src={fixtures_vol},dst=/fixtures', PYTHON_IMAGE, 'python3', '-c',
             "import pathlib,sys; p=pathlib.Path('/fixtures/dynamic/config.yml'); "
             "tmp=p.with_suffix('.tmp'); tmp.write_bytes(sys.stdin.buffer.read()); tmp.replace(p)"],
            input=content.encode())

    def wait_for(self, container, path, status, contains=b''):
        # Probe from inside the isolated network; no published ports or Internet
        # access are needed by any acceptance container.
        script = f'''import ssl,urllib.request,urllib.error,time
context=ssl.create_default_context(cafile='/fixtures/ca.crt')
last=None
for attempt in range(70):
 try:
  with urllib.request.urlopen('https://gateway:8443'+{path!r},context=context,timeout=1) as response:
   actual,body=response.status,response.read()
 except urllib.error.HTTPError as error:
  actual,body=error.code,error.read()
 except OSError as error:
  last=str(error);time.sleep(0.2);continue
 if actual=={status!r} and {contains!r} in body: break
 last=(actual,body[:200]);time.sleep(0.2)
else: raise SystemExit(str(last))
'''
        result = subprocess.run(['docker', 'exec', container, 'python3', '-c', script],
                                capture_output=True, timeout=90)
        self.assertEqual(0, result.returncode, result.stderr.decode())

    def test_real_tls_mtls_reload_and_acme_storage_on_both_architectures(self):
        images = json.loads(os.environ['OPENPARROT_TRAEFIK_TEST_IMAGES'])
        self.assertEqual({'amd64', 'arm64'}, set(images))
        for arch, image in images.items():
            with self.subTest(architecture=arch), tempfile.TemporaryDirectory() as directory:
                root = Path(directory).resolve(); (root / 'dynamic').mkdir()
                self.certificates(root); self.configuration(root, '/one')
                identity = 'opci-traefik-test-' + uuid.uuid4().hex[:12]
                network, upstream, gateway, volume, fixtures_vol = [
                    identity + '-' + x for x in ('net', 'upstream', 'gateway', 'acme', 'fixtures')
                ]
                created_network = created_volume = created_fixtures = False
                containers = []
                try:
                    run(['docker', 'network', 'create', '--internal', network]); created_network = True
                    run(['docker', 'volume', 'create', volume]); created_volume = True
                    run(['docker', 'volume', 'create', fixtures_vol]); created_fixtures = True
                    self.sync_fixtures_volume(root, fixtures_vol)
                    common = ['--cap-drop=ALL', '--security-opt=no-new-privileges', '--read-only',
                              '--pids-limit=64', '--memory=256m', '--cpus=1']
                    run(['docker', 'run', '--rm', '--network=none', *common, '--user=0:0',
                         '--cap-add=CHOWN', '--cap-add=FOWNER', '--cap-add=DAC_OVERRIDE',
                         '--mount', f'type=volume,src={volume},dst=/storage', PYTHON_IMAGE,
                         'python3', '-c', "import os,pathlib; p=pathlib.Path('/storage'); f=p/'acme.json'; "
                         "f.write_text('{\"fixture\":{}}'); os.chown(p,65532,10001); os.chown(f,65532,10001); p.chmod(0o700); f.chmod(0o600)"])
                    run(['docker', 'run', '-d', '--name', upstream, '--network', network, '--network-alias=upstream',
                         *common, '--user=65532:10001', '--mount', f'type=volume,src={fixtures_vol},dst=/fixtures,readonly',
                         PYTHON_IMAGE, 'python3', '-c', SERVER]); containers.append(upstream)
                    run(['docker', 'run', '-d', '--name', gateway, '--network', network, '--platform', 'linux/' + arch,
                         *common, '--user=65532:10001', '--network-alias=gateway',
                         '--tmpfs=/tmp:rw,noexec,nosuid,nodev,size=16m',
                         '--mount', f'type=volume,src={fixtures_vol},dst=/fixtures,readonly',
                         '--mount', f'type=volume,src={volume},dst=/letsencrypt',
                         '--env=CF_DNS_API_TOKEN=local-test-only', image,
                         '--providers.file.directory=/fixtures/dynamic', '--providers.file.watch=true',
                         '--entrypoints.websecure.address=:8443', '--global.checknewversion=false',
                         '--global.sendanonymoususage=false', '--certificatesresolvers.fixture.acme.email=test@example.invalid',
                         '--certificatesresolvers.fixture.acme.storage=/letsencrypt/acme.json',
                         '--certificatesresolvers.fixture.acme.caserver=https://acme.example.invalid/directory',
                         '--certificatesresolvers.fixture.acme.dnschallenge.provider=cloudflare']); containers.append(gateway)
                    self.wait_for(upstream, '/one', 200, b'traefik-client')
                    # Change only the client pair paths, as in an online mesh renewal.
                    self.write_volume_config(fixtures_vol, self.configuration(root, '/one', pair='renewed-client'))
                    self.wait_for(upstream, '/one', 200, b'renewed-client')
                    self.write_volume_config(fixtures_vol, self.configuration(root, '/two'))
                    self.wait_for(upstream, '/two', 200, b'path=/two')
                    self.wait_for(upstream, '/one', 404)
                    self.write_volume_config(fixtures_vol, self.configuration(root, '/two', client=False))
                    self.wait_for(upstream, '/two', 502)
                    self.write_volume_config(fixtures_vol, self.configuration(root, '/two'))
                    self.wait_for(upstream, '/two', 200, b'traefik-client')
                    # Exercise the same identity, permissions and preserved ACME
                    # bytes after Traefik has actually opened the real volume.
                    result = run(['docker', 'run', '--rm', '--network=none', *common, '--user=65532:10001',
                         '--mount', f'type=volume,src={volume},dst=/storage', PYTHON_IMAGE, 'python3', '-c',
                         "import os,pathlib,stat; p=pathlib.Path('/storage/acme.json'); "
                         "assert (p.stat().st_uid,p.stat().st_gid,stat.S_IMODE(p.stat().st_mode))==(65532,10001,0o600); "
                         "original=p.read_bytes(); assert original==b'{\"fixture\":{}}'; "
                         "f=os.open(p,os.O_RDWR); os.close(f); print('ACME preserved')"])
                    self.assertIn('ACME preserved', result)
                finally:
                    for container in reversed(containers):
                        subprocess.run(['docker', 'rm', '-f', container], capture_output=True, timeout=30)
                    if created_fixtures:
                        run(['docker', 'volume', 'rm', fixtures_vol])
                    if created_volume:
                        run(['docker', 'volume', 'rm', volume])
                    if created_network:
                        run(['docker', 'network', 'rm', network])


if __name__ == '__main__':
    unittest.main()
