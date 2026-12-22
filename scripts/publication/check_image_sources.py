#!/usr/bin/env python3
"""Require matching, hash-verified sources for redistributed package binaries.

The review is keyed by the complete versioned SBOM purl. Adding a new OS package
version requires reviewing its corresponding source again. Calling a separate
GPL command does not relicense OpenParrotAI, but shipping that command in an image
still requires compliance for the command itself. Third-party services pulled
directly from upstream are not copied.
"""
import argparse
import hashlib
import json
from pathlib import Path
import re
import time
import urllib.error
import urllib.parse
import urllib.request

import os_license_evidence as license_evidence


def check(image, assets, review_path=Path('third-party/container-sources.json'), source_cache=None, offline=False):
    if not re.fullmatch(r'[a-z0-9][a-z0-9-]{0,79}',image):
        raise ValueError('Invalid image evidence name')
    assets=Path(assets)
    if assets.is_symlink() or not assets.is_dir():
        raise ValueError('Image evidence requires a regular directory')
    source_cache=Path(source_cache) if source_cache is not None else assets
    if source_cache.is_symlink() or not source_cache.is_dir():
        raise ValueError('Source cache requires a regular directory')
    review_path=Path(review_path)
    reviews=json.loads(review_path.read_text())['packages']
    policy=license_evidence.load(review_path.with_name('os-license-supplements.json'))
    required={}
    supplements={}
    materials={}
    sbom_hashes={}
    for arch in ('amd64','arm64'):
        sbom_bytes=(assets/f'{image}-{arch}.cdx.json').read_bytes()
        sbom_hashes[arch]=license_evidence.sha256(sbom_bytes)
        sbom=json.loads(sbom_bytes)
        if not sbom.get('components'):
            raise ValueError('Image SBOM contains no package inventory')
        for component in sbom.get('components',[]):
            licenses=' '.join(entry.get('expression','') or entry.get('license',{}).get('id','')
                              or entry.get('license',{}).get('name','')
                              for entry in component.get('licenses',[]))
            purl=component.get('purl','')
            if purl.startswith(('pkg:deb/','pkg:apk/','pkg:rpm/')) and (not licenses.strip()
                    or all(word in ('NONE','NOASSERTION','UNKNOWN') for word in licenses.upper().split())):
                record, texts=license_evidence.supplement(component,arch,policy,reviews.get(purl),review_path.parent)
                if purl in supplements and supplements[purl]!=record:
                    raise ValueError('Conflicting package license supplements')
                supplements[purl]=record
                materials.update(texts)
                required[purl]=reviews.get(purl)
            if any(marker in licenses.upper() for marker in ('GPL','MPL','CDDL','EPL')):
                purl=component.get('purl')
                if not purl:
                    raise ValueError('Package requiring corresponding source has no versioned identity')
                required[purl]=reviews.get(purl)
    missing=[purl for purl,review in required.items() if not review]
    if missing:
        raise ValueError('Corresponding source archives need review in third-party/container-sources.json: '+', '.join(sorted(missing)))
    evidence={}
    for purl,review in required.items():
        if not review.get('reviewed_by') or not review.get('archives'):
            raise ValueError('Incomplete corresponding-source review for '+purl)
        names=[]
        contents={}
        descriptors={}
        for source in review['archives']:
            url,digest=source['url'],source['sha256']
            parsed=urllib.parse.urlsplit(url)
            if (parsed.scheme!='https' or not parsed.hostname
                    or parsed.username is not None or parsed.password is not None
                    or parsed.query or parsed.fragment or len(digest)!=64
                    or any(c not in '0123456789abcdef' for c in digest)):
                raise ValueError('Source archive requires HTTPS and SHA-256')
            # Debian descriptors refer to the exact original archive basenames.
            # Hash-only renaming breaks dpkg-source even when every byte is present.
            name=urllib.parse.unquote(parsed.path.rsplit('/',1)[-1])
            if (not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9._+~\-]{0,199}',name)
                    or not name.endswith(('.dsc','.asc','.tar','.tar.gz','.tar.xz','.tar.bz2',
                                         '.tar.zst','.tar.lz','.tar.lzma','.diff.gz','.zip','.tgz'))):
                raise ValueError('Source archive requires a safe original archive filename')
            destination=source_cache/name
            if destination.is_symlink():
                raise ValueError('Source archive destination must not be a symlink')
            if not destination.exists():
                if offline:
                    raise ValueError('Offline source archive is missing: ' + name)
                for attempt in range(1, 6):
                    try:
                        with urllib.request.urlopen(url,timeout=120) as response:
                            data=response.read()
                        break
                    except urllib.error.HTTPError as err:
                        if err.code not in (429, 500, 502, 503, 504) or attempt == 5:
                            raise
                        time.sleep(min(30, 3 * attempt))
                    except (urllib.error.URLError, TimeoutError):
                        if attempt == 5:
                            raise
                        time.sleep(min(30, 3 * attempt))
                if hashlib.sha256(data).hexdigest()!=digest:
                    raise ValueError('Corresponding-source hash mismatch')
                with destination.open('xb') as stream:
                    stream.write(data)
            elif hashlib.sha256(destination.read_bytes()).hexdigest()!=digest:
                raise ValueError('Existing corresponding-source hash mismatch')
            data=destination.read_bytes()
            contents[name]=(license_evidence.sha256(data),len(data))
            if name.endswith('.dsc'):
                if len(data)>2_000_000:raise ValueError('Source descriptor exceeds limit')
                descriptors[name]=data
            names.append(name)
        license_evidence.verify_debian_sources(review,contents,descriptors)
        evidence[purl]=names
    if supplements:
        receipt={'schema':1,'original_sbom_sha256':sbom_hashes,'packages':supplements,
                 'original_sboms_modified':False,'license_texts_are_original':True}
        archive=license_evidence.material_archive(materials,receipt)
        license_evidence.immutable_file(assets/f'{image}-os-license-materials.tar.gz',archive)
        license_evidence.immutable_file(assets/f'{image}-license-supplement.json',
            (json.dumps(receipt,indent=2,sort_keys=True)+'\n').encode())
    license_evidence.immutable_file(assets/f'{image}-corresponding-source.json',
        (json.dumps(evidence,indent=2)+'\n').encode())


if __name__=='__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('image', help='Image name used by the generated SBOM filenames')
    parser.add_argument('assets', help='Directory containing per-architecture CycloneDX SBOMs')
    parser.add_argument('--review', default='third-party/container-sources.json',
                        help='Reviewed corresponding-source inventory')
    parser.add_argument('--source-cache', help='Separate source-file staging directory')
    parser.add_argument('--offline', action='store_true', help='Reject missing source files without network access')
    args = parser.parse_args()
    check(args.image, args.assets, Path(args.review), args.source_cache, args.offline)
