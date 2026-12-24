"""Compile shared navigation templates into MaaFramework recognition/actions.

Inheritance is resolved here, not by a second runtime interpreter. A logical
click is one And recognition on one image followed by one native action.
"""
from copy import deepcopy
from collections import Counter
import json
from math import ceil
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def write(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + '\n', encoding='utf8', newline='\n')


def landmark_geometry(root):
    """Authored crop coordinates in the game's 940 x 590 layout."""
    directory = root / 'agent/data/navigation'
    hubs = json.loads((directory/'hubs.json').read_text(encoding='utf8'))
    scroll = json.loads((directory/'stage-scroll.json').read_text(encoding='utf8'))
    geometry = {asset['path']: (asset['crop'], asset['source_origin'], None)
                for asset in hubs['assets'] if 'source_origin' in asset}
    layouts = {item['source']['sha256']: (item['source_bounds'][:2], item['axis'])
               for item in scroll['maps'] if 'source' in item}
    for asset in scroll['assets']:
        if 'crop' in asset and asset['source_sha256'] in layouts:
            origin, axis = layouts[asset['source_sha256']]
            geometry[asset['path']] = (asset['crop'], origin, axis)
    return geometry


def landmark_fast_roi(roi, geometry):
    """Restrict only stationary axes, always inside the original search area."""
    if not isinstance(roi, list) or len(roi) != 4 or not all(type(v) is int and v >= 0 for v in roi):
        return None
    crop, origin, scroll_axis = geometry
    scale = 720 / 590
    margin = 32  # Allow viewport centering and AIR layout differences, in normalized pixels.
    result = list(roi)
    for i, axis in enumerate(('x', 'y')):
        if axis == scroll_axis:
            continue
        size = round((crop[i+2] - crop[i]) * scale)
        position = round((origin[i] + crop[i]) * scale)
        start = max(roi[i], position - margin)
        end = min(roi[i] + roi[i+2], position + size + margin)
        if end - start < size:
            return None
        result[i], result[i+2] = start, end - start
    return result if result != roi else None


def _fixed_probes(bank):
    """Expand authored screen crops at build time, never the action's match box."""
    from refresh_roi import BASE_W, BASE_H
    probes = deepcopy(bank['recognizers'])
    margin = bank['fixed_probe_margin']
    radius = margin['min_px']

    def pad(params):
        roi = params.get('roi')
        if not isinstance(roi, list) or len(roi) != 4 or 'roi_offset' in params:
            return  # A relative probe follows its anchor already.
        x, y, width, height = roi
        if min(x, y) < 0 or min(width, height) <= 0:
            return
        # The short side stays at 720. Horizontal drift grows toward the right.
        # One extra horizontal pixel covers percentage rounding on small probes.
        dx = max(radius, ceil((x + width / 2) * margin['width_drift_px'] / BASE_W) + 1)
        left, top = max(0, x - dx), max(0, y - radius)
        # Maa clips to the actual frame. Clipping at the authored width here
        # would lose the right edge of close buttons on slightly wider frames.
        params['roi'] = [left, top, x + width + dx - left,
                         min(BASE_H, y + height + radius) - top]

    for name, probe in probes.items():
        params = probe.get('param', {})
        template = params.get('template')
        if (probe.get('type') != 'TemplateMatch' or not isinstance(template, str)
                or not template.startswith('navigation/templates/') or params.get('index', 0) != 0
                or not isinstance(params.get('roi'), list) or 'roi_offset' in params):
            continue
        pad(params)
        # Only the color sample paired with a fixed template may move.
        color = probes.get(name + '_Color', {})
        if color.get('type') == 'ColorMatch':
            pad(color['param'])
    return probes


def compile_library(bank, root=ROOT):
    nodes = {}
    for name, recognition in _fixed_probes(bank).items():
        nodes[name] = dict(deepcopy(bank['templates']['read']), recognition=recognition)
    for ident, screen in bank['screens'].items():
        parts = list(screen['all_of'])
        # Cheap fixed ROI colour tests reject an unrelated panel before its
        # template match. The source colour calibration remains unchanged.
        parts.sort(key=lambda name: bank['recognizers'].get(name, {}).get('type') != 'ColorMatch')
        nodes['Nav_See_' + ident] = dict(deepcopy(bank['templates']['read']),
            recognition=dict(type='And', param=dict(all_of=parts)))
    for name, action in bank['actions'].items():
        nodes[name] = dict(deepcopy(bank['templates'][action['base']]),
            recognition=dict(type='And', param=dict(all_of=action['all_of'], box_index=action['box_index'])))
        if 'post_delay' in action:
            nodes[name]['post_delay'] = action['post_delay']
    nodes.update(deepcopy(bank.get('nodes', {})))
    # Province landmarks are boolean guards, never input coordinates. Or stops
    # after the first matching landmark while retaining every source template,
    # ROI and per-template threshold. Do not apply this to ranked click targets.
    geometry = landmark_geometry(root)
    for name in bank.get('boolean_template_nodes', []):
        node = nodes[name]
        recognition = node['recognition']
        params = recognition.get('param', {})
        templates = params.get('template')
        if (recognition.get('type') != 'TemplateMatch' or not isinstance(templates, list)
                or not templates or params.get('index', 0) != 0
                or node.get('action', {}).get('type') != 'DoNothing'):
            raise ValueError('Boolean template guard must not select a ranked input target: ' + name)
        nearby, alternatives = [], []
        for index, template in enumerate(templates):
            part = deepcopy(params)
            part['template'] = template
            thresholds = part.get('threshold')
            if isinstance(thresholds, list):
                if not thresholds:
                    raise ValueError('Empty template thresholds: ' + name)
                part['threshold'] = thresholds[min(index, len(thresholds) - 1)]
            if template in bank.get('landmark_thresholds', {}):
                part['threshold'] = bank['landmark_thresholds'][template]
            alternatives.append(dict(recognition=dict(type='TemplateMatch', param=part)))
            if template in geometry:
                roi = landmark_fast_roi(part.get('roi'), geometry[template])
                if roi:
                    nearby.append(dict(recognition=dict(type='TemplateMatch', param=dict(part, roi=roi))))
        node['recognition'] = dict(type='Or', param=dict(any_of=nearby + alternatives))
    # Unused source probes stay in the source bank, not in the loaded pipeline.
    used = set(bank.get('public_recognizers', []))
    used.update('Nav_See_' + ident for ident in bank['screens'])
    used.update(bank['actions'])
    used.update(bank.get('nodes', {}))

    def references(value):
        if isinstance(value, str) and value in nodes:
            yield value
        elif isinstance(value, dict):
            for item in value.values(): yield from references(item)
        elif isinstance(value, list):
            for item in value: yield from references(item)

    pending = list(used)
    while pending:
        for name in references(nodes[pending.pop()]):
            if name not in used:
                used.add(name)
                pending.append(name)
    nodes = {name: node for name, node in nodes.items() if name in used}
    counts = Counter(name for value in nodes.values() for name in references(value))
    inline = {name for name in bank['recognizers'] if counts[name] == 1
              and name not in bank.get('public_recognizers', [])}

    def fold(value):
        if isinstance(value, dict):
            for key, item in value.items():
                if key in ('all_of', 'any_of'):
                    value[key] = [dict(sub_name=part, recognition=deepcopy(nodes[part]['recognition']))
                                  if isinstance(part, str) and part in inline else part for part in item]
                fold(value[key])
        elif isinstance(value, list):
            for item in value: fold(item)
    for value in nodes.values(): fold(value)
    # A source-only leaf does not need its own editor/runtime node. Repeated
    # predicates remain named references, preserving actual configuration reuse.
    return {name: node for name, node in nodes.items() if name not in inline}


def build(root=ROOT):
    bank = json.loads((root / 'tools/navigation_library.json').read_text(encoding='utf8'))
    from mainline_tasks import stages, names
    bank['routines']['stages'].update({names(stage)['target']:stage['town'] for stage in stages(root)})
    nodes = compile_library(bank, root)
    from refresh_roi import write_generated_pipeline
    write_generated_pipeline(root / 'assets/resource/base/pipeline/navigation.json', nodes)
    write(root / 'agent/data/navigation/routines.json', bank['routines'])
    return nodes


if __name__ == '__main__':
    print('Compiled', len(build()), 'shared navigation nodes')
