# SPDX-License-Identifier: Apache-2.0
"""In-memory GitHub Release transport for module and Report tests."""

from collections import Counter
import gzip
import hashlib
import io
import json
from urllib.parse import parse_qs, urlsplit

import lean_module_remote as transport


class Service:
    def __init__(self):
        self.releases = {}
        self.creates = Counter()
        self.files = {}
        self.ref = None
        self.patches = []
        self.uploads = 0
        self.reads = []
        self.page_updates = []

    def api(self, path, **args):
        body = json.loads(args['payload']) if args.get('payload') else {}
        if path.startswith('releases/tags/'):
            tag = path.split('/')[-1]
            if tag not in self.releases:
                raise transport.host.GitHubCommandError(1, ['gh'], stderr='HTTP 404: missing')
            return self.releases[tag]
        if path == 'releases':
            tag = body['tag_name']
            self.creates[tag] += 1
            release = {**body, 'id': len(self.releases) + 1, 'draft': False, 'assets': []}
            self.releases[tag] = release
            return release
        if path.startswith('releases/assets/'):
            assert args['method'] == 'PATCH' and body.get('label') in ('', transport.VERIFIED_INDEX, transport.VERIFIED_REPORT_INDEX)
            asset_id = int(path.split('/')[-1])
            asset = next(a for r in self.releases.values() for a in r['assets'] if a['id'] == asset_id)
            asset.update(body)
            self.patches.append(asset_id)
            return asset
        if path.startswith('releases/') and args['method'] == 'PATCH':
            rid = int(path.split('/')[1])
            release = next(r for r in self.releases.values() if r['id'] == rid)
            release.update(body)
            self.page_updates.append(rid)
            return release
        if path.startswith('releases/'):
            rid = int(path.split('/')[1])
            assets = next(r['assets'] for r in self.releases.values() if r['id'] == rid)
            page = int(parse_qs(urlsplit(path).query)['page'][0])
            return assets[(page-1)*100:page*100]
        if path.startswith('git/ref/tags/'):
            source = transport.TAG.fullmatch(path.split('/')[-1])[1]
            return {'object': {'type': 'commit', 'sha': source}}
        if path.startswith('git/matching-refs/tags/'):
            prefix = path.removeprefix('git/matching-refs/tags/')
            return [{'ref': 'refs/tags/' + tag} for tag in self.releases if tag.startswith(prefix)]
        if path.startswith('git/refs'):
            self.ref = body['sha']
            return {}
        if path.startswith('compare/'):
            return {'merge_base_commit': {'sha': self.ref}}
        raise ValueError(path)

    def request(self, url, *, method='GET', path=None, headers=None, accept=None, authenticate=True, redirect=False, payload=None):
        if method == 'HEAD' and '/releases/download/' in url:
            assert not authenticate and redirect
            tag, name = urlsplit(url).path.split('/')[-2:]
            if (tag, name) not in self.files:
                raise transport.host.GitHubCommandError(1, ['HEAD'], stderr='HTTP 404: missing')
            response = io.BytesIO(b'')
            response.status = 302
            return response
        if '/releases/expanded_assets/' in url:
            assert method == 'GET' and not authenticate and accept == 'text/html'
            tag = urlsplit(url).path.split('/')[-1]
            assets = self.releases.get(tag, {}).get('assets', [])
            body = ''.join(f'<li><a href="/{transport.host.REPO}/releases/download/{tag}/{a["name"]}"></a>'
                           f'<clipboard-copy value="{a["digest"]}"></clipboard-copy></li>'
                           for a in assets if a['state'] == 'uploaded').encode()
            etag = '"' + hashlib.sha256(body).hexdigest() + '"'
            if headers.get('If-None-Match') == etag:
                raise transport.host.GitHubCommandError(1, ['GET'], stderr='HTTP 304: ')
            response = io.BytesIO(gzip.compress(body))
            response.headers = {'ETag': etag, 'Content-Encoding': 'gzip'}
            return response
        if method == 'DELETE':
            asset_id = int(urlsplit(url).path.split('/')[-1])
            for tag, release in self.releases.items():
                for asset in release['assets']:
                    if asset['id'] == asset_id:
                        release['assets'].remove(asset)
                        self.files.pop((tag, asset['name']), None)
                        return io.BytesIO(b'')
            raise AssertionError('missing asset to delete')
        params = parse_qs(urlsplit(url).query)
        rid = int(urlsplit(url).path.split('/')[-2])
        tag, release = next((tag, r) for tag, r in self.releases.items() if r['id'] == rid)
        payload = path.read_bytes()
        name = params['name'][0]
        if any(a['name'] == name for a in release['assets']):
            raise transport.host.GitHubCommandError(1, ['gh'], stderr='HTTP 422: already_exists')
        if 'label' in params:
            expected = transport.VERIFIED_REPORT_INDEX if tag.endswith('-report') else transport.VERIFIED_INDEX
            assert name == transport.INDEX and params['label'] == [expected]
        asset = {'name': name, 'label': params.get('label', [None])[0], 'digest': 'sha256:' + hashlib.sha256(payload).hexdigest(),
                 'id': self.uploads + 1, 'size': len(payload), 'state': 'uploaded'}
        self.files[tag, name] = payload
        release['assets'].append(asset)
        self.uploads += 1
        return io.BytesIO(json.dumps(asset).encode())

    def asset(self, asset, tag, offset=0, length=None):
        self.reads.append((asset['name'], offset, length))
        data = self.files[tag, asset['name']]
        yield data[offset:offset+length] if length is not None else data[offset:]
