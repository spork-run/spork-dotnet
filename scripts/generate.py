#!/usr/bin/env python3
"""Generate src/Spork/Generated/*.g.cs from openapi.snapshot.json.

Usage (from repo root):
    curl -s https://api.spork.run/openapi.json -o openapi.snapshot.json
    python -I scripts/generate.py openapi.snapshot.json src/Spork/Generated
"""
import hashlib
import json
import os
import re
import sys

# Schemas exposed by the SDK (same surface as spork-go, plus nothing account/team-admin).
MODELS = [
    'GetBalanceResponse', 'EstimateCostRequest', 'EstimateCostResponse',
    'ListJobsResponse', 'GetJobResponse', 'PurgeJobResponse', 'UsageResponse', 'BillingPacksResponse',
    'RemoveBackgroundRequest', 'RemoveBackgroundResponse',
    'TransformImageRequest', 'TransformImageResponse',
    'HtmlToPdfRequest', 'HtmlToPdfResponse',
    'ScreenshotWebsiteRequest', 'ScreenshotWebsiteResponse',
    'UrlToMarkdownRequest', 'UrlToMarkdownResponse',
    'UrlToJsonRequest', 'UrlToJsonResponse',
    'TranscribeAudioRequest', 'TranscribeAudioResponse',
    'GenerateImageRequest', 'GenerateImageResponse',
    'WebhookSecretResponse', 'RotateWebhookSecretResponse', 'TestWebhookResponse',
    'ListWebhookDeliveriesResponse', 'TestWebhookRequest', 'ErrorResponse',
]

ENDPOINTS = [
    ('Balance', '/v1/balance'), ('Estimate', '/v1/estimate'), ('Jobs', '/v1/jobs'),
    ('Usage', '/v1/usage'), ('BillingPacks', '/v1/billing/packs'), ('BgRemove', '/v1/bg-remove'),
    ('Image', '/v1/image'), ('Pdf', '/v1/pdf'), ('Screenshot', '/v1/screenshot'),
    ('Markdown', '/v1/markdown'), ('Extract', '/v1/extract'), ('Transcribe', '/v1/transcribe'),
    ('ImageGenerate', '/v1/image-generate'), ('WebhookSecret', '/v1/webhooks/secret'),
    ('WebhookSecretRotate', '/v1/webhooks/secret/rotate'), ('WebhookTest', '/v1/webhooks/test'),
    ('WebhookDeliveries', '/v1/webhooks/deliveries'),
]

# (class name, schema path that holds the enum) — string constants, forward compatible.
ENUMS = [
    ('Tools', 'EstimateCostRequest.tool'),
    ('JobStatuses', 'GetJobResponse.status'),
    ('FluxModels', 'GenerateImageRequest.model'),
    ('AspectRatios', 'GenerateImageRequest.aspect_ratio'),
    ('ViewportPresets', 'ScreenshotWebsiteRequest.viewport_preset'),
    ('ImageFormats', 'TransformImageRequest.format'),
    ('ScreenshotTypes', 'ScreenshotWebsiteRequest.type'),
    ('FitModes', 'TransformImageRequest.fit'),
    ('WaitUntil', 'HtmlToPdfRequest.wait_until'),
    ('MarkdownSources', 'UrlToMarkdownRequest.source'),
    ('TranscribeTasks', 'TranscribeAudioRequest.task'),
    ('TranscribeTimestamps', 'TranscribeAudioRequest.timestamps'),
    ('TranscribeFormats', 'TranscribeAudioRequest.response_format'),
    ('WebhookFormats', 'TestWebhookRequest.webhook_format'),
    ('Resolutions', 'GenerateImageRequest.resolution'),
    ('MediaTypes', 'HtmlToPdfRequest.media'),
    ('WatermarkPositions', 'TransformImageRequest.watermark_position'),
    ('BgRemoveSizes', 'RemoveBackgroundRequest.size'),
    ('BgRemoveSubjects', 'RemoveBackgroundRequest.type'),
    ('Tiers', 'GetBalanceResponse.tier'),
]

# Inline objects that are identical across requests get one shared class.
SHARED = {'cookie': 'Cookie', 'basic_auth': 'BasicAuth', 'margin': 'PdfMargin', 'clip': 'ClipRect'}


def singular(word):
    if word == 'cookies':
        return 'cookie'
    if word.endswith('ies'):
        return word[:-3] + 'y'
    if word.endswith('s') and not word.endswith('ss'):
        return word[:-1]
    return word


def pascal(name):
    parts = re.split(r'[^0-9A-Za-z]+', name)
    out = ''.join(p[:1].upper() + p[1:] for p in parts if p)
    if out[:1].isdigit():
        out = 'V' + out
    return out


def const_name(value):
    special = {'webp': 'WebP', 'domcontentloaded': 'DomContentLoaded', 'networkidle0': 'NetworkIdle0',
               'networkidle2': 'NetworkIdle2', 'klein-4b': 'Klein4B', 'klein-9b': 'Klein9B',
               '4k': 'Size4K', '50MP': 'Size50MP'}
    if ':' in value:
        a, b = value.split(':')
        return f'Ratio{a}x{b}'
    return special.get(value, pascal(value) or 'Empty')


def xml(text):
    text = (text or '').replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;')
    return ' '.join(text.split())


def strip_null(s):
    """Return (schema_without_null, nullable)."""
    if not isinstance(s, dict):
        return s, False
    t = s.get('type')
    if isinstance(t, list):
        rest = [x for x in t if x != 'null']
        if len(rest) == 1:
            s2 = dict(s); s2['type'] = rest[0]
            return s2, 'null' in t
    for key in ('anyOf', 'oneOf'):
        if key in s:
            opts = [o for o in s[key] if o.get('type') != 'null']
            nullable = len(opts) != len(s[key])
            if len(opts) == 1:
                merged = dict(opts[0])
                if 'description' in s and 'description' not in merged:
                    merged['description'] = s['description']
                return merged, nullable
            merged = dict(s); merged[key] = opts
            return merged, nullable
    return s, False


class Gen:
    def __init__(self, spec):
        self.spec = spec
        self.schemas = spec['components']['schemas']
        self.classes = []  # list of (name, lines)

    def resolve(self, s):
        if isinstance(s, dict) and '$ref' in s:
            return self.schemas[s['$ref'].split('/')[-1]]
        return s

    def cs_type(self, s, owner, prop, is_response):
        """Return (base C# type, is_value_type)."""
        s, _ = strip_null(self.resolve(s))
        if 'anyOf' in s or 'oneOf' in s:
            # Mixed union (e.g. int | "10%"): requests accept any value, responses expose raw JSON.
            return ('object' if not is_response else 'JsonElement'), (is_response)
        t = s.get('type')
        if t == 'string':
            return 'string', False
        if t == 'integer':
            return 'long', True
        if t == 'number':
            return 'double', True
        if t == 'boolean':
            return 'bool', True
        if t == 'array':
            item, _ = self.cs_type(s.get('items', {}), owner, singular(prop), is_response)
            return f'List<{item}>', False
        if t == 'object':
            props = s.get('properties')
            ap = s.get('additionalProperties')
            if not props:
                if isinstance(ap, dict) and ap:
                    v, _ = self.cs_type(ap, owner, prop + 'Value', is_response)
                    return f'Dictionary<string, {v}>', False
                return 'JsonElement', True
            base = re.sub(r'(Request|Response)$', '', owner) if owner in MODELS else owner
            name = SHARED.get(prop) or SHARED.get(prop + 's') or base + pascal(prop)
            self.emit_class(name, s, is_response)
            return name, False
        return 'JsonElement', True

    def emit_class(self, name, s, is_response, doc=None):
        if any(c[0] == name for c in self.classes):
            return
        slot = [name, None]
        self.classes.append(slot)
        required = set(s.get('required', []))
        lines = []
        d = doc or s.get('description')
        if d:
            lines.append(f'    /// <summary>{xml(d)}</summary>')
        lines.append(f'    public sealed class {name}')
        lines.append('    {')
        for pname, pschema in s.get('properties', {}).items():
            raw = self.resolve(pschema)
            base_s, nullable = strip_null(raw)
            ctype, is_value = self.cs_type(pschema, name, pname, is_response)
            desc = raw.get('description') or base_s.get('description')
            if desc:
                lines.append(f'        /// <summary>{xml(desc)}</summary>')
            prop = pascal(pname)
            if prop == name:
                prop += 'Value'
            non_null = is_response and pname in required and not nullable
            if is_value:
                typ = ctype if non_null else ctype + '?'
                init = ''
            elif non_null and ctype == 'string':
                typ, init = 'string', ' = "";'
            elif non_null and ctype.startswith(('List<', 'Dictionary<')):
                typ, init = ctype, ' = new();'
            elif non_null:
                typ, init = ctype, ' = new();'
            else:
                typ, init = ctype + '?', ''
            lines.append(f'        [JsonPropertyName("{pname}")]')
            lines.append(f'        public {typ} {prop} {{ get; set; }}{init}')
            lines.append('')
        if lines[-1] == '':
            lines.pop()
        lines.append('    }')
        slot[1] = lines

    def models(self):
        for m in MODELS:
            s = self.resolve(self.schemas[m])
            self.emit_class(m, s, m.endswith('Response'))
        return self.classes

    def enum_values(self, path):
        schema, prop = path.split('.')
        s = self.resolve(self.schemas[schema])['properties'][prop]
        s, _ = strip_null(self.resolve(s))
        if s.get('type') == 'array':
            s, _ = strip_null(s['items'])
        return s['enum']


def main():
    spec_path, out_dir = sys.argv[1], sys.argv[2]
    raw = open(spec_path, 'rb').read()
    spec = json.loads(raw)
    version = spec['info']['version']
    digest = hashlib.sha256(raw).hexdigest()[:12]
    header = f'// <auto-generated>Generated from Spork OpenAPI {version} ({digest}) by scripts/generate.py. Do not edit.</auto-generated>\n#nullable enable\n'
    os.makedirs(out_dir, exist_ok=True)
    g = Gen(spec)

    out = [header, 'using System.Collections.Generic;', 'using System.Text.Json;',
           'using System.Text.Json.Serialization;', '', 'namespace Spork', '{']
    blocks = ['\n'.join(lines) for _, lines in g.models()]
    out.append('\n\n'.join(blocks))
    out.append('}')
    with open(os.path.join(out_dir, 'Models.g.cs'), 'w', encoding='utf-8', newline='\n') as f:
        f.write('\n'.join(out) + '\n')

    c = [header, 'namespace Spork', '{',
         '    /// <summary>API constants generated from the OpenAPI spec.</summary>',
         '    public static class SporkApi', '    {',
         f'        /// <summary>OpenAPI version this SDK was generated from.</summary>',
         f'        public const string ApiVersion = "{version}";',
         '        /// <summary>Production API base URL.</summary>',
         '        public const string DefaultBaseUrl = "https://api.spork.run";', '    }', '',
         '    /// <summary>REST endpoint paths.</summary>',
         '    public static class Endpoints', '    {']
    for n, p in ENDPOINTS:
        assert p in spec['paths'], p
        c.append(f'        public const string {n} = "{p}";')
    c.append('    }')
    for cls, path in ENUMS:
        vals = g.enum_values(path)
        c += ['', f'    /// <summary>Known values for <c>{path.split(".")[1]}</c>. New values may be added by the API.</summary>',
              f'    public static class {cls}', '    {']
        for v in vals:
            c.append(f'        public const string {const_name(v)} = "{v}";')
        c.append('    }')
    c.append('}')
    with open(os.path.join(out_dir, 'Constants.g.cs'), 'w', encoding='utf-8', newline='\n') as f:
        f.write('\n'.join(c) + '\n')
    print(f'OpenAPI {version} ({digest}): {len(g.classes)} classes, {len(ENUMS)} enums, {len(ENDPOINTS)} endpoints')


if __name__ == '__main__':
    main()
