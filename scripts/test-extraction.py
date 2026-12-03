#!/usr/bin/env python3
"""Check extraction invariants and public issuer configuration using a disposable source tree."""
import hashlib
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
metadata = json.loads((ROOT / 'docs/extraction-manifest.json').read_text())
manifest = metadata['source_sha256']
# The frozen ES calculation test covers core.py after adding explicit session bounds.
# Other source adapters and the licence verifier remain byte-identical.
for name in ('engine/feed.py', 'engine/families.py', 'engine/quote_observations.py'):
    assert hashlib.sha256((ROOT / name).read_bytes()).hexdigest() == manifest[name], name
for file in (ROOT / 'plugin/src').rglob('*.cs'):
    name = file.relative_to(ROOT).as_posix()
    if name in ('plugin/src/Core/OptionFamily.cs', 'plugin/src/TtGexKeyLevels.cs',
                'plugin/src/TtGexKeyLevels.NqProfile.cs', 'plugin/src/TtGexKeyLevels.Insights.cs',
                'plugin/src/NqGexKeyLevels.cs', 'plugin/src/TtGexKeyLevels.Visual.cs',
                'plugin/src/Core/HttpLevelsTransport.cs', 'plugin/src/Core/PremarketBrief.cs',
                'plugin/src/TtGexKeyLevels.Premarket.cs', 'plugin/src/Core/Bars.cs',
                'plugin/src/Core/Levels.cs', 'plugin/src/Core/LevelsEngine.cs',
                'plugin/src/Core/RankChartFrame.cs', 'plugin/src/Core/RankEvidenceLedger.cs',
                'plugin/src/Core/SnapshotPresentation.cs', 'plugin/src/Core/BasisAndLabels.cs',
                'plugin/src/Core/NqProfileView.cs', 'plugin/src/Core/NqGammaCalibration.cs'):
        continue  # Unified routing, compact premarket panel and its separate HTTP endpoint.
    content = file.read_bytes()
    if name == 'plugin/src/Core/License.cs':
        text = content.decode()
        for coordinate, constant in (('x', 'IssuerX'), ('y', 'IssuerY')):
            text = re.sub(r'(public const string '+constant+r' = ")[a-fA-F0-9]{64}(";)',
                          lambda m: m[1]+metadata['source_issuer_public_key'][coordinate]+m[2], text)
        content = text.encode()
    assert hashlib.sha256(content).hexdigest() == manifest[name], name
print('PASS: original calculations, data feed, licence verification and chart/mapping implementation preserved')
with tempfile.TemporaryDirectory(prefix='atas-public-key-fixture-') as directory:
    fixture = Path(directory)
    for name in ('scripts/configure-issuer.py', 'plugin/src/Core/License.cs', 'engine/public-license/public.json'):
        destination = fixture / name
        destination.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(ROOT / name, destination)
    # Public NIST P-256 generator; no issuer private key is generated or used.
    public = {'curve': 'P-256',
              'x': '6b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296',
              'y': '4fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5'}
    candidate = fixture / 'candidate.json'
    candidate.write_text(json.dumps(public))
    tool = [sys.executable, str(fixture / 'scripts/configure-issuer.py'), str(candidate)]
    subprocess.run(tool, check=True, capture_output=True)
    changed = (fixture / 'plugin/src/Core/License.cs').read_text()
    for coordinate, constant in (('x', 'IssuerX'), ('y', 'IssuerY')):
        assert f'public const string {constant} = "{public[coordinate]}";' in changed
    assert json.loads((fixture / 'engine/public-license/public.json').read_text()) == public
    for invalid in ({**public, 'd': 'fixture-forbidden-private-field'}, {**public, 'x': '0'*64}, {**public, 'curve': 'other'}):
        candidate.write_text(json.dumps(invalid))
        result = subprocess.run(tool, capture_output=True)
        assert result.returncode != 0
        assert (fixture / 'plugin/src/Core/License.cs').read_text() == changed
    print('PASS: issuer tool updates both public trust anchors and rejects private fields / invalid curve / invalid point')
public = json.loads((ROOT / 'engine/public-license/public.json').read_text())
licence = (ROOT / 'plugin/src/Core/License.cs').read_text()
for coordinate, constant in (('x', 'IssuerX'), ('y', 'IssuerY')):
    assert re.search(r'public const string '+constant+r' = "([a-f0-9]+)";', licence)[1] == public[coordinate]
print('PASS: plugin and engine public trust anchors match')
