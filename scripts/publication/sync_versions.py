#!/usr/bin/env python3
"""Keep package versions in sync with release.json; check unless --write is used."""
import argparse
import json
from pathlib import Path
import re


def synchronize(root, write=False):
    root=Path(root)
    release=json.loads((root/'release.json').read_text())
    version=release['version']
    changes={}
    def json_version(path, callback):
        file=root/path
        value=json.loads(file.read_text())
        previous=json.dumps(value,sort_keys=True)
        callback(value)
        if json.dumps(value,sort_keys=True)!=previous:
            changes[file]=json.dumps(value,indent=2)+'\n'
    if (root/'package.json').exists():
        def update_package(value):value['version']=version
        json_version('package.json',update_package)
        def update_lock(value):
            value['version']=version
            value['packages']['']['version']=version
        json_version('package-lock.json',update_lock)
        json_version('src-tauri/tauri.conf.json',update_package)
        def update_ios(value):value['bundle']['iOS']['bundleVersion']=str(release['mobile_build'])
        json_version('src-tauri/tauri.ios.conf.json',update_ios)
        def update_android(value):value['bundle'].setdefault('android',{})['versionCode']=release['mobile_build']
        json_version('src-tauri/tauri.android.conf.json',update_android)
        mobile_files = {
            'src-tauri/gen/apple/project.yml': [
                (r'(CFBundleShortVersionString: )[\w.-]+', version.split('-')[0]),
                (r'(CFBundleVersion: ")[0-9]+', str(release['mobile_build']))],
            'src-tauri/gen/apple/openparrotai-tauri_iOS/Info.plist': [
                (r'(<key>CFBundleShortVersionString</key>\s*<string>)[^<]+', version.split('-')[0]),
                (r'(<key>CFBundleVersion</key>\s*<string>)[^<]+', str(release['mobile_build']))],
            'src-tauri/gen/android/app/build.gradle.kts': [
                (r'(getProperty\("tauri.android.versionName", ")[^"]+', version),
                (r'(getProperty\("tauri.android.versionCode", ")[0-9]+', str(release['mobile_build']))]
        }
        for name, replacements in mobile_files.items():
            file=root/name
            text=file.read_text()
            for pattern,replacement in replacements:
                text,count=re.subn(pattern,lambda match:match[1]+replacement,text)
                if count!=1:raise ValueError('Missing generated mobile version: '+name)
            if text!=file.read_text():changes[file]=text
        for name in ('src-tauri/Cargo.toml','src-tauri/crates/openparrot-core/Cargo.toml'):
            file=root/name
            text,count=re.subn(r'(?m)^version = "[^"]+"$',f'version = "{version}"',file.read_text(),count=1)
            if count!=1:raise ValueError('Missing Rust package version: '+name)
            if text!=file.read_text():changes[file]=text
        lock=root/'src-tauri/Cargo.lock'
        text=lock.read_text()
        for name in ('openparrotai-tauri','openparrot-core'):
            text,count=re.subn(r'(\[\[package\]\]\nname = "'+name+r'"\nversion = ")[^"]+',r'\g<1>'+version,text)
            if count!=1:raise ValueError('Missing own package in Cargo.lock: '+name)
        if text!=lock.read_text():changes[lock]=text
    props=root/'services/Directory.Build.props'
    if props.exists():
        text,count=re.subn(r'<Version>[^<]+</Version>',f'<Version>{version}</Version>',props.read_text())
        if count!=1:raise ValueError('Missing .NET package version')
        if 'apiContract' in release:
            text,count=re.subn(r'<OpenParrotApiContract>[^<]+</OpenParrotApiContract>',f'<OpenParrotApiContract>{release["apiContract"]}</OpenParrotApiContract>',text)
            if count!=1:raise ValueError('Missing backend API contract metadata')
            text,count=re.subn(r'<OpenParrotMinimumAppVersion>[^<]+</OpenParrotMinimumAppVersion>',f'<OpenParrotMinimumAppVersion>{release["minimumAppVersion"]}</OpenParrotMinimumAppVersion>',text)
            if count!=1:raise ValueError('Missing backend minimum app version metadata')
        if text!=props.read_text():changes[props]=text
    if write:
        for file,text in changes.items():file.write_text(text)
    elif changes:
        raise ValueError('Run scripts/publication/sync_versions.py --write: '+', '.join(str(f.relative_to(root)) for f in changes))
    return list(changes)


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--root',default='.')
    parser.add_argument('--write',action='store_true')
    args=parser.parse_args()
    for path in synchronize(args.root,args.write):print(path)
