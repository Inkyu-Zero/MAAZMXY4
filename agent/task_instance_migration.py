"""Pure migration of MFA queue rows, saved options and deleted-task markers."""
from copy import deepcopy

SEPARATOR = '<|||>'
LEGACY_OPTIONS = {'回放文件', '任务脚本来源', '刷取次数', '自动恢复'}


def previous_tasks(installed, selected, retired):
    """Prefer current identity. Infer an entry change only from a unique predecessor."""
    candidates = {}
    for task in installed:
        name, entry = task.get('name'), task.get('entry')
        if name in selected and isinstance(entry, str) and (name, entry) not in retired:
            candidates.setdefault(name, {})[entry] = task
    result = {}
    for name, entries in candidates.items():
        entry = selected[name]['entry']
        if entry in entries:
            result[name] = entries[entry]
        elif len(entries) == 1:
            result[name] = next(iter(entries.values()))
    return result


def _history(values, redirects, retired):
    # MFA uses seen-but-absent keys to remember deletions. Never reconstruct this
    # list from the queue or normalize unrelated entries during a resource sync.
    def keys(pair):
        name, entry = pair
        return (name + SEPARATOR + entry, name + ':' + entry)

    removed = {key for pair in retired for key in keys(pair)}
    rename = {key: keys(new)[0] for old, new in redirects.items() for key in keys(old)}
    existing = {value for value in values if isinstance(value, str)}
    seen = {keys(new)[0] for new in redirects.values() if not existing.isdisjoint(keys(new))}
    result = []
    for value in values:
        if isinstance(value, str):
            if value in removed:
                continue
            if value in rename:
                value = rename[value]
                if value in seen:
                    continue
                seen.add(value)
        result.append(value)
    return result


def _count(value):
    try:
        count = int(str(value).strip())
    except ValueError:
        return None
    return count if count == -1 or 1 <= count <= 2147483647 else None


def _renamed(name, previous, definitions):
    if name in definitions:
        return name
    label = previous.get('label')
    if label:
        matches = [key for key, item in definitions.items() if item.get('label') == label
                   and item.get('type', 'select') == previous.get('type', 'select')]
        if len(matches) == 1:
            return matches[0]
    return None


def _migrate_index(choice, previous, schema):
    # Indices are positions, not case identities. Never reuse a removed case's
    # position for an unrelated choice (e.g. switching an opt-in feature on).
    index = choice.get('index')
    old_cases, cases = previous.get('cases', []), schema.get('cases', [])
    if type(index) is not int or not cases or not old_cases:
        return
    if [case.get('name') for case in old_cases] == [case.get('name') for case in cases]:
        return
    if 0 <= index < len(old_cases):
        case = old_cases[index]
        names = {item['name']: item for item in cases}
        name = _renamed(case.get('name'), case, names)
        if name is not None:
            choice['index'] = next(i for i, item in enumerate(cases) if item['name'] == name)
            return
    choice['index'] = next((i for i, item in enumerate(cases) if item['name'] == schema.get('default_case')), 0)


def _migrate_data(data, previous, schema):
    old = {item['name']: item for item in previous.get('inputs', [])}
    inputs = {item['name']: item for item in schema.get('inputs', [])}
    for key in list(data):
        target = _renamed(key, old.get(key, {}), inputs)
        if target and target not in data:
            data[target] = data.pop(key)


def _choices(choices, old_options, options, removed=None):
    # Work on a private copy. Exact keys outrank label aliases, and the host
    # builds a dictionary by name so a rename must not produce a duplicate.
    occupied = {item.get('name') for item in choices if isinstance(item, dict)}
    result = []
    for item in choices:
        if not isinstance(item, dict) or not isinstance(item.get('name'), str):
            result.append(item)
            continue
        name = item['name']
        previous = old_options.get(name, {})
        if removed is None and name not in options:
            result.append(item)
            continue
        target = _renamed(name, previous, options)
        if target is None or (name != target and target in occupied):
            if not removed or name not in removed:
                result.append(item)
            continue
        occupied.add(target)
        item['name'] = target
        schema = options[target]
        _migrate_index(item, previous, schema)
        if isinstance(item.get('data'), dict):
            _migrate_data(item['data'], previous, schema)
        for key in ('sub_options', 'option', 'children'):
            if isinstance(item.get(key), list):
                item[key] = _choices(item[key], old_options, options, removed)
        result.append(item)
    return result


def _update_row(item, task, previous, old_options, options, defaults, retired_options):
    row = deepcopy(item)
    for key, value in task.items():
        if key in {'option', 'repeat_count', 'default_check', 'label'}:
            continue
        if key == 'entry' or value != previous.get(key):
            row[key] = value
    if previous.get('repeatable') and 'repeatable' not in task:
        row.pop('repeatable', None)
    choices = row.get('option', [])
    if not isinstance(choices, list):
        raise ValueError('原生任务选项格式无效。')
    old_names = set(previous.get('option', []))
    new_names = set(task.get('option', []))
    # A pipeline input and native repetition are different controls. Do not
    # turn either one's implicit default into a permanent user preference.
    native = _count(row.get('repeat_count'))
    if task.get('repeatable') and '刷取次数' not in new_names and native is None:
        legacy = next((v for v in choices if isinstance(v, dict) and v.get('name') == '刷取次数'), {})
        data = legacy.get('data')
        if isinstance(data, dict) and (count := _count(data.get('刷取次数'))) is not None:
            row['repeat_count'] = count

    removed = old_names | retired_options | LEGACY_OPTIONS
    migrated = _choices(choices, old_options, options, removed)
    known = {item.get('name') for item in migrated if isinstance(item, dict)}
    replacing = len(migrated) != len(choices) or previous.get('entry') != task['entry']
    for default in defaults:
        name = default['name']
        if name in known or (not replacing and name in old_names and name in old_options):
            continue
        added = deepcopy(default)
        if name == '刷取次数' and previous.get('repeatable') and native is not None:
            added['data']['刷取次数'] = str(native)
        migrated.append(added)
    if migrated or 'option' in row:
        row['option'] = migrated
    return row


def shared_schemas(installed, old_options, options):
    # A partial update can change a global selector used by other tasks. Include
    # its parents so that saved sub-options are visited even if the parent is unchanged.
    affected = {key for key, value in options.items() if key in old_options
                and any(value.get(field) != old_options[key].get(field) for field in ('cases', 'inputs'))}
    if not affected:
        return {}
    while True:
        parents = {key for key, schema in old_options.items() if key not in affected
                   and any(child in affected for case in schema.get('cases', []) for child in case.get('option', []))}
        if not parents:
            break
        affected.update(parents)
    shared = {key: options.get(key, old_options[key]) for key in affected}
    return {(item.get('name'), item.get('entry')): shared for item in installed
            if not affected.isdisjoint(item.get('option', []))}


def migrate_instance(original, *, previous, tasks, old_options, schemas, retired, retired_options, shared):
    """Walk the queue once. Preserve clones, custom entries, ordering and sparse instances."""
    items, history = original.get('TaskItems', []), original.get('CurrentTasks', [])
    if not isinstance(items, list) or not isinstance(history, list):
        raise ValueError('实例任务列表格式无效。')
    redirects = {(name, old['entry']): (name, tasks[name]['entry']) for name, old in previous.items()
                 if old['entry'] != tasks[name]['entry']}
    present = {(item.get('name'), item.get('entry')) for item in items if isinstance(item, dict)}
    rows, binding_rows = [], []
    for item in items:
        if not isinstance(item, dict):
            rows.append(item)
            continue
        name, entry = item.get('name'), item.get('entry')
        key = (name, entry)
        if key in retired or (key in redirects and redirects[key] in present):
            continue  # A mixed-version queue already has the migrated row.
        task = tasks.get(name)
        if task is None or (entry != task['entry'] and key not in redirects):
            if key in shared and isinstance(item.get('option'), list):
                choices = _choices(deepcopy(item['option']), old_options, shared[key])
                item = dict(item, option=choices)
            rows.append(item)
            continue
        binding_rows.append(item)
        options, defaults = schemas[name]
        prior = previous.get(name, {})
        # Rows already using the new entry store indices in the new schema.
        source_options = options if prior and entry != prior['entry'] else old_options
        rows.append(_update_row(item, task, prior, source_options, options, defaults, retired_options))
    result = original.copy()
    if 'TaskItems' in original:
        result['TaskItems'] = rows
    if 'CurrentTasks' in original and (redirects or retired):
        result['CurrentTasks'] = _history(history, redirects, retired)
    return result, binding_rows
