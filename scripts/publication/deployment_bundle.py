#!/usr/bin/env python3
"""Create a self-describing deployment bundle pinned to public images."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import tarfile
import tempfile
import posixpath
import urllib.parse
from release import archive

NAMES = {'connect','workspace','route','session','settings','identity','egress',
         'monitor','monitor-socket-proxy'}
IMAGE_REGISTRY_PREFIXES = (
    'ghcr.io/openparrotai/openparrot-',
)
SCENARIOS = ('home','local-images','cloud-cloudflare','cloud-namecheap')
REQUIRED = {
    'OPENPARROT_POSTGRES_PASSWORD', 'OPENPARROT_ROUTE_POSTGRES_PASSWORD',
    'OPENPARROT_SESSION_POSTGRES_PASSWORD', 'OPENPARROT_SETTINGS_POSTGRES_PASSWORD',
    'OPENPARROT_SETTINGS_WRAPPING_CERTIFICATE_PASSWORD',
    'OPENPARROT_IDENTITY_POSTGRES_PASSWORD', 'OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_EMAIL',
    'OPENPARROT_IDENTITY_BOOTSTRAP_ADMIN_PASSWORD',
    'OPENPARROT_DOCKER_SOCKET_GID',
}
SECRET_MARKERS = ('PASSWORD', 'API_KEY', 'TOKEN', 'SECRET')


def load_images(path):
    images = {}
    for line in Path(path).read_text().splitlines():
        prefixes = '|'.join(re.escape(prefix) for prefix in IMAGE_REGISTRY_PREFIXES)
        match = re.fullmatch(rf"(?:{prefixes})([a-z-]+)@sha256:([0-9a-f]{{64}})", line)
        if not match or match[1] in images or match[2] == '0' * 64:
            raise ValueError('Invalid, duplicate or placeholder image digest')
        images[match[1]] = line
    if set(images) != NAMES:
        raise ValueError('Exactly eleven backend images are required')
    return images


def dotenv(path):
    result = {}
    for line in Path(path).read_text().splitlines():
        if not line or line.startswith('#'):
            continue
        match = re.fullmatch(r'([A-Z][A-Z0-9_]*)=(.*)', line)
        if not match or match[1] in result:
            raise ValueError('Invalid or duplicate dotenv assignment: ' + line[:80])
        result[match[1]] = match[2]
    return result


def environment_schema(stage):
    scenarios = {}
    for scenario in SCENARIOS:
        defaults = dotenv(stage/scenario/'defaults/openparrot.env')
        compose_files = [stage/scenario/'compose.yml']
        if scenario != 'local-images':
            compose_files.append(stage/'common/compose/secure.yml')
        compose_required = set()
        for compose_file in compose_files:
            for key, operator in re.findall(r'\$\{([A-Z][A-Z0-9_]*)(:?[-?]?)',
                                             compose_file.read_text()):
                if operator in ('?', ':?'):
                    compose_required.add(key)
        missing = compose_required - set(defaults)
        if missing:
            raise ValueError(f'{scenario} defaults omit required Compose variables: '
                             + ', '.join(sorted(missing)))
        required = set(REQUIRED)
        required.update(compose_required)
        release_images = {key for key in defaults if key.endswith('_IMAGE') and key != 'OPENPARROT_WEBSITE_IMAGE'}
        required.update(release_images)
        required.discard('OPENPARROT_WEBSITE_IMAGE')
        if scenario == 'home':
            required.add('OPENPARROT_HOME_HOSTNAME')
        elif scenario == 'cloud-cloudflare':
            required.update(('OPENPARROT_PUBLIC_HOST', 'OPENPARROT_TLS_ACME_EMAIL',
                             'CLOUDFLARE_DNS_API_TOKEN'))
        elif scenario == 'cloud-namecheap':
            required.update(('OPENPARROT_PUBLIC_HOST', 'OPENPARROT_TLS_ACME_EMAIL',
                             'NAMECHEAP_API_USER', 'NAMECHEAP_API_KEY'))
        variables = {}
        for key, value in sorted(defaults.items()):
            value_type = ('boolean' if value in ('true', 'false') else
                          'integer' if re.fullmatch(r'[0-9]+', value or 'x') else 'string')
            variables[key] = {
                'type': value_type,
                'required': key in required,
                'secret': any(marker in key for marker in SECRET_MARKERS),
                'updatePolicy': 'release' if key in release_images else 'preserve',
            }
        variables['OPENPARROT_SECURITY_CLIENT_API_KEY'].update({
            'requiredWhen': {'OPENPARROT_SECURITY_CLIENT_API_KEY_ENABLED': 'true'},
            'minimumLength': 32,
        })
        variables['OPENPARROT_SECURITY_CLIENT_USER_ID']['requiredWhen'] = {
            'OPENPARROT_SECURITY_CLIENT_API_KEY_ENABLED': 'true'}
        variables['OPENPARROT_SECURITY_CLIENT_ALLOWED_AGENT_IDS']['requiredWhen'] = {
            'OPENPARROT_SECURITY_CLIENT_API_KEY_ENABLED': 'true'}
        if 'OPENPARROT_SECURITY_INTERNAL_API_KEY' in variables:
            variables['OPENPARROT_SECURITY_INTERNAL_API_KEY'].update({
                'requiredWhen': {'OPENPARROT_SECURITY_ALLOW_LEGACY_INTERNAL_API_KEY': 'true'},
                'minimumLength': 32,
            })
        scenarios[scenario] = {'variables': variables}
    return {'schemaVersion': 1, 'scenarios': scenarios}


def file_inventory(stage):
    inventory = {}
    for path in sorted(stage.rglob('*')):
        if path.is_file() and path.name != 'deployment-release.json':
            relative = path.relative_to(stage).as_posix()
            inventory[relative] = {
                'sha256': hashlib.sha256(path.read_bytes()).hexdigest(),
                'mode': 0o755 if path.stat().st_mode & 0o111 else 0o644,
            }
    return inventory


def rewrite_bundle_documentation(stage, version):
    """Keep package-local links; pin references outside the bundle to its release."""
    stage = stage.resolve()
    for path in stage.rglob('*.md'):
        relative = path.relative_to(stage).as_posix()
        source = relative if relative.startswith('RELEASE-NOTES-DEPLOYMENT') else 'deployments/' + relative

        def rewrite(match):
            target = match[2]
            url = urllib.parse.urlsplit(target)
            if url.scheme or url.netloc or not url.path:
                return match[0]
            resolved = (path.parent / urllib.parse.unquote(url.path)).resolve()
            if resolved.is_relative_to(stage) and resolved.exists():
                return match[0]
            source_target = posixpath.normpath(posixpath.join(posixpath.dirname(source), url.path))
            if source_target.startswith('../') or source_target.startswith('/'):
                raise ValueError('Documentation link escapes source repository: ' + relative)
            destination = f'https://github.com/OpenParrotAi/openparrot-backend/blob/v{version}/{source_target}'
            if url.fragment:
                destination += '#' + url.fragment
            return match[1] + destination + match[3]

        path.write_text(re.sub(r'(\[[^\]]*\]\()([^\s)]+)(\))', rewrite, path.read_text()))


def bundle(root, images, output):
    root, output = Path(root), Path(output)
    metadata = json.loads((root/'release.json').read_text())
    compatibility = json.loads((root/'deployments/release-compatibility.json').read_text())
    source_versions = compatibility.get('inPlaceFromVersions')
    if (compatibility.pop('schemaVersion', None) != 1
            or compatibility.get('postgresMajor') != 18
            or compatibility.get('databaseMigration') not in ('none', 'fresh-install')
            or not isinstance(source_versions, list)
            or not source_versions
            or not isinstance(metadata.get('version'), str)
            or not re.fullmatch(r'\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?', metadata['version'])
            or any(not isinstance(value, str)
                   or not re.fullmatch(r'\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?', value)
                   for value in source_versions)
            or not re.fullmatch(r'\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?',
                                compatibility.get('freshInstallBeforeVersion', ''))
            or compatibility.get('legacyAdoption') != {'allowed': True, 'postgresMajor': 18}):
        raise ValueError('Deployment compatibility policy is invalid or does not include this release')
    # Reapplying this exact immutable release must not require approving a new
    # upgrade baseline whenever its version changes. Other source versions stay
    # explicitly controlled by the reviewed policy.
    if metadata['version'] not in source_versions:
        compatibility['inPlaceFromVersions'] = [*source_versions, metadata['version']]
    revision = subprocess.check_output(['git','-C',str(root),'rev-parse','HEAD'],text=True).strip()
    compatibility['legacySourceRevisions'] = [
        revision if value == 'SELF' else value
        for value in compatibility.get('legacySourceRevisions', [])
    ]
    if (not compatibility['legacySourceRevisions']
            or len(set(compatibility['legacySourceRevisions'])) != len(compatibility['legacySourceRevisions'])
            or any(not re.fullmatch(r'[0-9a-f]{40}', value)
                   for value in compatibility['legacySourceRevisions'])):
        raise ValueError('Legacy adoption requires explicit source revisions')
    output.mkdir(parents=True,exist_ok=True)
    manifest = {'schemaVersion':1,'sourceRevision':revision,'images':images}
    (output/'backend-images.lock.json').write_text(json.dumps(manifest,indent=2)+'\n')
    with tempfile.TemporaryDirectory() as temp:
        stage = Path(temp)/'openparrot'
        shutil.copytree(root/'deployments',stage, ignore=shutil.ignore_patterns('__pycache__', '*.pyc'))
        for scenario in SCENARIOS:
            defaults = stage/scenario/'defaults/openparrot.env'
            content = defaults.read_text()
            for name,reference in images.items():
                key = 'OPENPARROT_'+name.upper().replace('-','_')+'_IMAGE'
                content,count = re.subn(r'^'+key+r'=.*$',key+'='+reference,content,flags=re.MULTILINE)
                if count != 1:
                    raise ValueError('Missing or duplicate image variable: '+key)
            defaults.write_text(content)
        (stage/'common/backend-images.lock.json').write_text(json.dumps(manifest,indent=2)+'\n')
        schema = environment_schema(stage)
        (stage/'common/environment-schema.json').write_text(json.dumps(schema,indent=2,sort_keys=True)+'\n')
        for name in ('LICENSE','NOTICE','RELEASE-NOTES-DEPLOYMENT.md'):
            shutil.copyfile(root/name,stage/name)
        rewrite_bundle_documentation(stage, metadata['version'])
        # Containers retain notices; the downloadable installation bundle also
        # carries the complete collected application dependency notices.
        shutil.copytree(root/'THIRD-PARTY-LICENSES',stage/'THIRD-PARTY-LICENSES')
        for path in stage.rglob('*'):
            parts = path.relative_to(stage).parts
            if (path.name in {'.env', 'openparrot-policy.json', 'openparrot-backup.env'}
                    or path.suffix in {'.key', '.p12', '.pfx'}
                    or (parts[0] in SCENARIOS and len(parts) > 1 and parts[1] in {
                        'certs', 'jwt', 'data', 'workspace', 'agent-workspaces', 'route-data',
                        'traefik', '.deployment-updates'})):
                raise ValueError('Runtime configuration, credentials and data must not be bundled')
        deployment_manifest = {
            'schemaVersion': 1,
            'releaseVersion': metadata['version'],
            'apiContract': metadata['apiContract'],
            'minimumAppVersion': metadata['minimumAppVersion'],
            'sourceRevision': revision,
            'scenarios': list(SCENARIOS),
            'compatibility': compatibility,
            'managedFiles': file_inventory(stage),
        }
        (stage/'deployment-release.json').write_text(
            json.dumps(deployment_manifest,indent=2,sort_keys=True)+'\n')
        artifact = output/f'openparrot-deployment-{metadata["version"]}.tar.gz'
        archive(artifact, [stage])
        catalog = {
            'schemaVersion': 1,
            'releaseVersion': metadata['version'],
            'apiContract': metadata['apiContract'],
            'minimumAppVersion': metadata['minimumAppVersion'],
            'sourceRevision': revision,
            'publishedArtifact': {
                'name': artifact.name,
                'sha256': hashlib.sha256(artifact.read_bytes()).hexdigest(),
                'size': artifact.stat().st_size,
            },
            'compatibility': deployment_manifest['compatibility'],
        }
        (output/'openparrot-deployment-release.json').write_text(
            json.dumps(catalog,indent=2,sort_keys=True)+'\n')


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root',default='.')
    parser.add_argument('--images',required=True)
    parser.add_argument('--output',required=True)
    args=parser.parse_args()
    bundle(args.root,load_images(args.images),args.output)
