"""Exact-package license notices supplement an unchanged scanner inventory."""
import gzip
import hashlib
import io
import json
from pathlib import Path
import re
import tarfile
from urllib.parse import parse_qsl, unquote


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def archive_fingerprint(archives):
    if not isinstance(archives, list) or not archives:
        raise ValueError('Complete source archive references required')
    rows = []
    for row in archives:
        if (not isinstance(row, dict) or not isinstance(row.get('url'), str)
                or not isinstance(row.get('sha256'), str)
                or not re.fullmatch(r'[a-f0-9]{64}', row['sha256'])):
            raise ValueError('Invalid source archive reference')
        rows.append([row['url'], row['sha256']])
    if len({row[0] for row in rows}) != len(rows):
        raise ValueError('Duplicate source archive reference')
    return sha256(json.dumps(sorted(rows), separators=(',', ':')).encode())


def package_identity(purl):
    if not isinstance(purl, str) or len(purl) > 1024 or not purl.startswith('pkg:deb/ubuntu/') or '#' in purl:
        raise ValueError('Supplement requires an exact Ubuntu package URL')
    path, separator, query = purl[len('pkg:deb/ubuntu/'):].partition('?')
    name, at, version = path.partition('@')
    name, version = unquote(name, errors='strict'), unquote(version, errors='strict')
    if (not separator or not at or not re.fullmatch(r'[a-z0-9][a-z0-9+.-]{0,199}', name)
            or not re.fullmatch(r'[A-Za-z0-9.+~:-]{1,256}', version)):
        raise ValueError('Supplement requires an exact versioned package URL')
    fields = parse_qsl(query, keep_blank_values=True, strict_parsing=True)
    qualifiers = dict(fields)
    if (len(fields) != len(qualifiers)
            or set(qualifiers) not in ({'arch', 'distro'}, {'arch', 'distro', 'epoch'})
            or qualifiers['arch'] not in ('amd64', 'arm64', 'all')
            or qualifiers['distro'] != 'ubuntu-24.04'):
        raise ValueError('Supplement package qualifiers differ')
    epoch = qualifiers.get('epoch')
    if epoch is not None and not re.fullmatch(r'[1-9][0-9]{0,9}', epoch):
        raise ValueError('Invalid supplement epoch')
    return name, (epoch + ':' if epoch else '') + version, qualifiers['arch']


def standard_fingerprint(standards):
    if not isinstance(standards, list) or not standards or len(standards) > 32:
        raise ValueError('Referenced standard license texts are required')
    rows = []
    for record in standards:
        if (not isinstance(record, dict) or not isinstance(record.get('name'), str)
                or not record['name'] or not isinstance(record.get('path'), str)
                or not re.fullmatch(r'[a-f0-9]{64}', str(record.get('sha256', '')))):
            raise ValueError('Invalid standard license reference')
        rows.append([record['name'], record['path'], record['sha256']])
    if any(len({row[index] for row in rows}) != len(rows) for index in range(3)):
        raise ValueError('Duplicate standard license reference')
    return sha256(json.dumps(sorted(rows), separators=(',', ':')).encode())


def load(path):
    path = Path(path)
    if path.is_symlink():
        raise ValueError('License supplement inventory must not be a symlink')
    if not path.exists():
        return {'schemaVersion': 1, 'packages': {}, 'standard_licenses': []}
    if path.is_symlink() or not path.is_file() or path.stat().st_size > 2_000_000:
        raise ValueError('Invalid license supplement inventory')
    value = json.loads(path.read_bytes())
    if (not isinstance(value, dict) or type(value.get('schemaVersion')) is not int
            or value['schemaVersion'] != 1 or not isinstance(value.get('packages'), dict)
            or not isinstance(value.get('standard_licenses'), list)):
        raise ValueError('Invalid license supplement inventory')
    return value


def notice(root, record):
    if not isinstance(record, dict) or not re.fullmatch(r'[a-f0-9]{64}', str(record.get('sha256', ''))):
        raise ValueError('A fixed notice checksum is required')
    digest = record['sha256']
    if record.get('path') != 'os-notices/' + digest + '.txt':
        raise ValueError('Notice requires its fixed content-addressed path')
    root = Path(root)
    path = root / record['path']
    if root.is_symlink() or (root / 'os-notices').is_symlink() or path.is_symlink() or not path.is_file():
        raise ValueError('License notice must be a regular file without symlink parents')
    if not 100 <= path.stat().st_size <= 2_000_000:
        raise ValueError('Invalid license notice size')
    content = path.read_bytes()
    if sha256(content) != digest:
        raise ValueError('License notice checksum differs')
    content.decode('utf-8')
    return digest + '.txt', content


def supplement(component, arch, policy, source_review, root):
    purl = component.get('purl')
    record = policy['packages'].get(purl)
    if not isinstance(record, dict) or not record.get('reviewed_by'):
        raise ValueError('OS package has no verified license classification: ' + str(purl))
    name, version, architecture = package_identity(purl)
    if ((name, version, architecture) != (record.get('name'), record.get('version'), record.get('architecture'))
            or (component.get('name'), component.get('version')) != (name, version)
            or architecture not in (arch, 'all')):
        raise ValueError('License supplement package identity differs')
    if (not isinstance(source_review, dict) or not source_review.get('reviewed_by')
            or record.get('source_name') != source_review.get('source_name')
            or record.get('source_version') != source_review.get('source_version')
            or not isinstance(record.get('source_name'), str) or not record['source_name']
            or not isinstance(record.get('source_version'), str) or not record['source_version']
            or record.get('source_archives_sha256') != archive_fingerprint(source_review.get('archives'))):
        raise ValueError('License supplement source identity differs')
    filename, content = notice(root, record.get('notice'))
    reference = 'LicenseRef-Ubuntu-Copyright-' + sha256(content)
    if record.get('license_reference') != reference:
        raise ValueError('License reference differs from original notice')
    standards = policy['standard_licenses']
    if record.get('standard_licenses_sha256') != standard_fingerprint(standards):
        raise ValueError('Referenced standard license inventory differs')
    materials = {filename: content}
    for standard in standards:
        standard_name, standard_content = notice(root, standard)
        if standard_name in materials:
            raise ValueError('Duplicate license material')
        materials[standard_name] = standard_content
    return {'name': name, 'version': version, 'architecture': architecture,
            'license_reference': reference, 'notice_sha256': sha256(content),
            'source_name': record['source_name'], 'source_version': record['source_version'],
            'source_archives_sha256': record['source_archives_sha256'],
            'materials': {key: sha256(value) for key, value in sorted(materials.items())}}, materials


def verify_debian_sources(review, contents, descriptors):
    """A reviewed descriptor must enumerate every source/patch file we supply."""
    if not review.get('source_name') and not review.get('source_version'):
        return  # Existing non-Debian / legacy reviewed-source contracts.
    if len(descriptors) != 1:
        raise ValueError('One exact Debian source descriptor is required')
    descriptor, content = next(iter(descriptors.items()))
    text = content.decode('utf-8').replace('\r\n', '\n').split('-----BEGIN PGP SIGNATURE-----', 1)[0]
    for field, expected in [('Source', review.get('source_name')), ('Version', review.get('source_version'))]:
        if not isinstance(expected, str) or re.findall(r'^' + field + r': (.+)$', text, re.M) != [expected]:
            raise ValueError('Debian source descriptor identity differs')
    blocks = re.findall(r'^Checksums-Sha256:\n((?:[ \t].*\n)+)', text, re.M)
    if len(blocks) != 1:
        raise ValueError('Complete Debian source checksums are required')
    expected = {}
    for line in blocks[0].splitlines():
        match = re.fullmatch(r'\s+([a-f0-9]{64})\s+([0-9]+)\s+([A-Za-z0-9][A-Za-z0-9._+~\-]{0,199})', line)
        if not match or match[3] in expected:
            raise ValueError('Invalid or duplicate Debian source checksum')
        expected[match[3]] = (match[1], int(match[2]))
    if set(expected) != set(contents) - {descriptor}:
        raise ValueError('Debian source bundle is incomplete or contains unlisted files')
    for name, (digest, size) in expected.items():
        if contents[name] != (digest, size):
            raise ValueError('Debian descriptor source checksum differs')


def immutable_file(path, content):
    path = Path(path)
    if path.is_symlink():
        raise ValueError('Evidence destination must not be a symlink')
    if path.exists():
        if not path.is_file() or path.read_bytes() != content:
            raise ValueError('Existing evidence differs; refusing overwrite')
        return
    with path.open('xb') as stream:
        stream.write(content)


def material_archive(materials, receipt):
    raw = io.BytesIO()
    with gzip.GzipFile(fileobj=raw, mode='wb', filename='', mtime=0) as compressed:
        with tarfile.open(fileobj=compressed, mode='w') as archive:
            data = dict(materials)
            data['license-supplement.json'] = json.dumps(receipt, indent=2, sort_keys=True).encode() + b'\n'
            for name, content in sorted(data.items()):
                item = tarfile.TarInfo('os-licenses/' + name)
                item.size = len(content)
                item.mode = 0o644
                archive.addfile(item, io.BytesIO(content))
    return raw.getvalue()
