#!/usr/bin/env python3
"""Run the existing local source stack with the private website removed."""
import argparse
import json
from pathlib import Path
import subprocess


def api_only(config):
    config['services'].pop('openparrotai-website',None)
    for service in config['services'].values():
        dependencies=service.get('depends_on',{})
        if isinstance(dependencies,dict): dependencies.pop('openparrotai-website',None)
        elif isinstance(dependencies,list): service['depends_on']=[d for d in dependencies if d!='openparrotai-website']
        environment=service.get('environment',{})
        for key,value in environment.items():
            if key.endswith('ExpectedServices') and isinstance(value,str):
                environment[key]=','.join(name for name in value.split(',') if name.strip()!='openparrotai-website')
    return config


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--env-file',required=True)
    parser.add_argument('compose_args',nargs=argparse.REMAINDER)
    args=parser.parse_args()
    root=Path(__file__).resolve().parents[2]
    common=['docker','compose','--project-directory',str(root/'docker'),
            '--env-file',str(Path(args.env_file).resolve())]
    raw=subprocess.check_output(common+['-f',str(root/'docker/compose.local-source.yml'),
                                       'config','--no-interpolate','--format','json'])
    config=api_only(json.loads(raw))
    commands=args.compose_args
    if commands[:1]==['--']: commands=commands[1:]
    if not commands: commands=['config','--quiet']
    subprocess.run(common+['-f','-']+commands,input=json.dumps(config).encode(),check=True)
