"""Sync selected native task definitions and their resource dependencies, with atomic backup.

Defaults to a read-only plan for all canonical tasks. Use --task to select tasks.
"""
from __future__ import annotations

import argparse
from copy import deepcopy
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import sys
import tempfile
from uuid import uuid4

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'agent'))
from legacy_script_bindings import plan_legacy_bindings
from script_library import _bindings_state, encode_binding_index, publish_new_file
from task_catalog import _configuration, custom_parameters, node_links
from task_instance_migration import migrate_instance, previous_tasks, shared_schemas

MAX_JSON_BYTES = 16 * 1024 * 1024


class SyncConflict(ValueError):
    pass


def _sha(raw):
    return hashlib.sha256(raw).hexdigest()


def _json(raw):
    if raw is None:
        raise ValueError('缺少必需的任务配置JSON文件。')
    if len(raw) > MAX_JSON_BYTES:
        raise ValueError('任务配置不能超过16MiB。')
    return json.loads(raw.decode('utf-8-sig'), parse_constant=lambda _value: (_ for _ in ()).throw(ValueError('JSON包含非有限数值。')))


def _encode(value):
    raw = (json.dumps(value, ensure_ascii=False, indent=2, allow_nan=False) + '\n').encode('utf8')
    if len(raw) > MAX_JSON_BYTES:
        raise ValueError('任务配置不能超过16MiB。')
    return raw


def _same_json(left, right):
    return json.dumps(left, sort_keys=True, ensure_ascii=False, allow_nan=False) == json.dumps(right, sort_keys=True, ensure_ascii=False, allow_nan=False)


def _safe(root, relative):
    if not isinstance(relative, str) or not relative or '\\' in relative or ':' in relative:
        raise ValueError('资源路径必须是工程内相对路径。')
    relative_path = PurePosixPath(relative)
    if relative_path.is_absolute() or any(part in {'.', '..'} for part in relative_path.parts):
        raise ValueError('资源路径不能越出指定工程。')
    path = root.joinpath(*relative_path.parts)
    if path == root or not path.resolve().is_relative_to(root.resolve()):
        raise ValueError('资源路径不能越出指定工程。')
    current = root
    for part in relative_path.parts:
        current /= part
        if current.is_symlink() or getattr(current, 'is_junction', lambda: False)():
            raise ValueError('任务安装路径不能经过符号链接或目录联接。')
    return path


def _read(path, inputs):
    raw = path.read_bytes() if path.exists() else None
    if path in inputs and inputs[path] != raw:
        raise SyncConflict('规划期间文件发生变化，未覆盖：' + str(path))
    inputs[path] = raw
    return raw


def _verify_inputs(inputs):
    for path, expected in inputs.items():
        current = path.read_bytes() if path.exists() else None
        if current != expected:
            raise SyncConflict('准备期间文件发生变化，停止安装：' + str(path))


def _publish(path, raw, expected):
    """Recheck the original bytes immediately before publishing a complete file."""
    current = path.read_bytes() if path.exists() else None
    if (None if current is None else _sha(current)) != expected:
        raise SyncConflict('写入前文件发生变化，未覆盖：' + str(path))
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=path.parent, prefix='.task-assets-', suffix='.tmp', delete=False) as stream:
            temporary = Path(stream.name)
            stream.write(raw)
            stream.flush()
            os.fsync(stream.fileno())
        current = path.read_bytes() if path.exists() else None
        if (None if current is None else _sha(current)) != expected:
            raise SyncConflict('暂存期间文件发生变化，未覆盖：' + str(path))
        if expected is None:
            publish_new_file(temporary, path)
        else:
            os.replace(temporary, path)
    finally:
        if temporary is not None and temporary.exists():
            try:
                temporary.unlink()
            except OSError:
                pass  # A published file remains committed if temporary cleanup fails.


def _templates(value):
    if isinstance(value, dict):
        for key, item in value.items():
            if key == 'template':
                values = [item] if isinstance(item, str) else item
                if not isinstance(values, list) or not values or any(not isinstance(name, str) for name in values):
                    raise ValueError('Pipeline模板引用无效。')
                yield from values
            else:
                yield from _templates(item)
    elif isinstance(value, list):
        for item in value:
            yield from _templates(item)


def _default_options(task, options):
    result = []
    for name in task.get('option', []):
        schema = options.get(name)
        if not isinstance(schema, dict):
            raise ValueError('任务专用选项缺失：' + str(name))
        selected = dict(name=name)
        if schema.get('type', 'select') == 'select':
            cases = schema.get('cases', [])
            default = schema.get('default_case', cases[0].get('name') if cases else None)
            indices = [index for index, case in enumerate(cases) if case.get('name') == default]
            if not indices:
                raise ValueError('任务选项缺少有效默认项：' + name)
            selected['index'] = indices[0]
        elif schema.get('type') == 'input':
            selected['data'] = {item['name']: str(item.get('default', '')) for item in schema.get('inputs', [])}
        else:
            raise ValueError('不支持的原生任务选项类型：' + name)
        result.append(selected)
    return result


def _strings(value):
    if isinstance(value, str): yield value
    elif isinstance(value, dict):
        for key, item in value.items():
            yield key
            yield from _strings(item)
    elif isinstance(value, list):
        for item in value: yield from _strings(item)


def _options_for(tasks, options):
    result, pending = {}, [name for task in tasks for name in task.get('option', [])]
    while pending:
        name = pending.pop()
        if name in result: continue
        if name not in options: raise ValueError('任务选项缺失：' + name)
        result[name] = options[name]  # Schemas are read-only across tasks and instances.
        pending += [value for value in _strings(options[name]) if value in options and value not in result]
    return result


def read_pipeline_files(source_root, source_prefix, source_inputs):
    """Load the same checked node index for task migration and release validation."""
    pipeline_files, node_files = {}, {}
    base = _safe(source_root, source_prefix + 'resource/base/pipeline')
    for path in sorted(base.rglob('*.json')):
        raw = _read(_safe(source_root, path.relative_to(source_root).as_posix()), source_inputs)
        value = _json(raw)
        if not isinstance(value, dict): raise ValueError('Pipeline必须是对象。')
        pipeline_files[path] = (raw, value)
        for node in value:
            if node in node_files:
                raise ValueError('Pipeline重复声明了节点：' + node)
            node_files[node] = path
    new_nodes = {name: value for _raw, pipeline in pipeline_files.values() for name, value in pipeline.items()}
    return pipeline_files, node_files, new_nodes


def validate_task_entries(tasks, node_files):
    for task in tasks:
        if task.get("entry") not in node_files:
            raise ValueError("Pipeline缺少任务入口：" + str(task.get("entry")))


def checked_links(nodes, definition):
    if not isinstance(definition, dict):
        raise ValueError("Pipeline节点格式无效。")
    links = list(node_links(nodes, definition))
    for link in links:
        if link not in nodes:
            raise ValueError("Pipeline包含缺失的后续节点：" + link)
    return links


def checked_templates(root, prefix, pipeline):
    templates = {}
    for template in sorted(set(_templates(pipeline))):
        path = _safe(root, prefix + "resource/base/image/" + template)
        if not path.is_file():
            raise ValueError("Pipeline源模板不存在：" + template)
        templates[template] = path
    return templates


def validate_task_resources(root, tasks):
    """Validate every packaged entry, including non-recorded daily tasks."""
    _, owners, nodes = read_pipeline_files(root, "", {})
    validate_task_entries(tasks, owners)
    for definition in nodes.values():
        checked_links(nodes, definition)
    checked_templates(root, "", nodes)


def prepare_task_assets(source_root, target_root, task_names=None, update_version=False):
    """Plan the existing migration without writes, for installers with a journal.

    The returned byte plans and input fingerprints are internal installation
    data, not the JSON report exposed by the command-line interface.
    """
    source_root, target_root = Path(source_root).resolve(), Path(target_root).resolve()
    source_inputs, target_inputs, plans = {}, {}, {}
    source_prefix = 'assets/' if _safe(source_root, 'assets/interface.json').is_file() else ''
    source_interface_path = _safe(source_root, source_prefix + 'interface.json')
    source_interface = _json(_read(source_interface_path, source_inputs))
    if (not isinstance(source_interface, dict) or not isinstance(source_interface.get('task'), list)
            or not isinstance(source_interface.get('option'), dict)
            or any(not isinstance(item, dict) for item in source_interface['task'])):
        raise ValueError('源任务定义格式无效。')
    tasks = [task for task in source_interface['task'] if task_names is None or task.get('name') in task_names]
    if not tasks or (task_names is not None and set(task_names) != {task['name'] for task in tasks}):
        raise ValueError('请选择源工程中存在的任务。')
    if len({task['name'] for task in tasks}) != len(tasks): raise ValueError('源任务名称重复。')
    options = _options_for(tasks, source_interface['option'])
    retired_tasks, retired_options = set(), set()
    migrations_path = _safe(source_root, 'agent/task-migrations.json')
    migrations_raw = _read(migrations_path, source_inputs)
    if task_names is None and migrations_raw is not None:
        migrations = _json(migrations_raw)
        if migrations.get('version') != 1:
            raise ValueError('不支持的任务迁移清单版本。')
        canonical = {(task['name'], task['entry']) for task in source_interface['task']}
        retired_tasks = {(item['name'], item['entry']) for item in migrations.get('retired_tasks', [])} - canonical
        retired_options = set(migrations.get('retired_options', [])) - set(source_interface['option'])
    pipeline_files, node_files, new_nodes = read_pipeline_files(source_root, source_prefix, source_inputs)
    validate_task_entries(tasks, node_files)
    pending = [task['entry'] for task in tasks]
    pending += [text for text in _strings([tasks, options]) if text in node_files]
    selected_files, navigation_metadata = set(), {}
    while pending:
        node = pending.pop()
        path = node_files[node]
        if path in selected_files: continue
        selected_files.add(path)
        value = pipeline_files[path][1]
        if not navigation_metadata and any(custom_parameters(definition).get('navigation') is not None
                                           for definition in value.values() if isinstance(definition, dict)):
            # Graph edges are selected at runtime and are not ordinary next
            # links. Follow the packaged resource declaration as well.
            directory = _safe(source_root, 'agent/data/navigation')
            manifest_path = _safe(source_root, 'agent/data/navigation/resources.json')
            manifest = _json(_read(manifest_path, source_inputs))
            names = manifest.get('pipelines')
            if manifest.get('version') != 1 or not isinstance(names, list) or not names:
                raise ValueError('导航资源依赖清单无效。')
            for name in names:
                if not isinstance(name, str) or '/' in name or not name.endswith('.json'):
                    raise ValueError('导航Pipeline依赖文件名无效。')
                dependency = _safe(source_root, source_prefix+'resource/base/pipeline/'+name)
                if dependency not in pipeline_files:
                    raise ValueError('缺少导航Pipeline依赖：' + name)
                pending.extend(pipeline_files[dependency][1])
            for metadata in sorted(directory.glob('*.json')):
                relative = metadata.relative_to(source_root).as_posix()
                navigation_metadata[relative] = _read(_safe(source_root, relative), source_inputs)
        for definition in value.values():
            pending.extend(checked_links(new_nodes, definition))
        pending += [text for text in _strings(value) if text in node_files]

    def plan_bytes(relative, raw):
        path = _safe(target_root, relative)
        old = _read(path, target_inputs)
        if raw != old:
            plans[relative] = (raw, old)

    def plan_json(relative, before, after):
        if not _same_json(before, after):
            plan_bytes(relative, _encode(after))

    if '生存大冒险答题策略' in options:
        from adventure_policy import verify_model
        model_path = 'agent/data/adventure_baseline.npz'
        model = _read(_safe(source_root, model_path), source_inputs)
        if not model:
            raise ValueError('缺少生存大冒险强化学习模型，请使用同版完整客户端。')
        for filename in ('adventure.json', 'adventure_ui.json'):
            relative = 'agent/data/' + filename
            raw = _read(_safe(source_root, relative), source_inputs)
            if not raw or not isinstance(document := _json(raw), dict):
                raise ValueError('缺少生存大冒险题库或界面数据：' + filename)
            if filename == 'adventure.json':
                verify_model(model, document)
            plan_bytes(relative, raw)
        plan_bytes(model_path, model)

    defaults = _read(_safe(source_root, source_prefix + 'resource/base/default_pipeline.json'), source_inputs)
    if defaults is not None:
        if not isinstance(_json(defaults), dict):
            raise ValueError('资源默认识别配置必须为对象。')
        plan_bytes('resource/base/default_pipeline.json', defaults)

    runtime_interface_path = _safe(target_root, 'interface.json')
    runtime_raw = _read(runtime_interface_path, target_inputs)
    if runtime_raw is None:
        raise ValueError('目标缺少运行目录 interface.json。')
    before = _json(runtime_raw)
    if (not isinstance(before, dict) or not isinstance(before.get('task'), list)
            or not isinstance(before.get('option'), dict)):
        raise ValueError('目标任务或选项列表格式无效。')
    after = deepcopy(before)
    if update_version:
        version = source_interface.get('version')
        if not isinstance(version, str) or not version.strip():
            raise ValueError('源客户端缺少有效版本号，未修改目标配置。')
        after['version'] = version
    by_name = {task['name']: task for task in tasks}
    previous = previous_tasks(before['task'], by_name, retired_tasks)
    after_tasks, installed = [], set()
    for item in after['task']:
        name, entry = item.get('name'), item.get('entry')
        if (name, entry) in retired_tasks:
            continue
        if name not in previous or previous[name]['entry'] != entry:
            after_tasks.append(item)
        elif name not in installed:
            after_tasks.append(deepcopy(by_name[name]))
            installed.add(name)
    after_tasks += [deepcopy(task) for task in tasks if task['name'] not in installed]
    after['task'] = after_tasks
    after['option'].update(options)
    # Keep legacy options when an unrelated custom task still references them.
    referenced, pending_options = set(), [name for task in after_tasks for name in task.get('option', [])]
    while pending_options:
        name = pending_options.pop()
        if name in referenced: continue
        referenced.add(name)
        pending_options += [value for value in _strings(after['option'].get(name, {}))
                            if value in after['option'] and value not in referenced]
    for name in retired_options - referenced:
        after['option'].pop(name, None)
    plan_json('interface.json', before, after)
    bundle_path = _safe(source_root, 'agent/recordings/manifest.json')
    bundle_raw = _read(bundle_path, source_inputs)
    if bundle_raw is not None:
        bundle = _json(bundle_raw)
        if bundle.get('version') != 1: raise ValueError('不支持的默认脚本清单版本。')
        for item in bundle.get('items', []):
            filename = item['file']
            if '/' in filename or not filename.endswith('.json') or filename == 'manifest.json':
                raise ValueError('默认录制文件名无效。')
            relative = 'agent/recordings/' + filename
            raw = _read(_safe(source_root, relative), source_inputs)
            if raw is None or _sha(raw) != item['sha256']: raise ValueError('默认录制校验失败：' + filename)
            plan_bytes(relative, raw)
        plan_bytes('agent/recordings/manifest.json', bundle_raw)
    for relative, raw in navigation_metadata.items():
        _json(raw)
        plan_bytes(relative, raw)
    if navigation_metadata:
        library = _json(navigation_metadata.get('agent/data/navigation/library.json'))
        if library.get('version') != 1 or not isinstance(library.get('assets'), list):
            raise ValueError('导航素材清单无效。')
        for asset in library['assets']:
            template = asset.get('path')
            if not isinstance(template, str) or not template.startswith('navigation/'):
                raise ValueError('导航素材必须位于独立的navigation目录。')
            raw = _read(_safe(source_root, source_prefix+'resource/base/image/'+template), source_inputs)
            if raw is None or _sha(raw) != asset.get('sha256'):
                raise ValueError('导航素材校验失败：' + template)
            plan_bytes('resource/base/image/'+template, raw)
    for path in sorted(selected_files):
        raw, pipeline = pipeline_files[path]
        plan_bytes(path.relative_to(source_root/source_prefix).as_posix(), raw)
        for template, source_template in checked_templates(source_root, source_prefix, pipeline).items():
            plan_bytes('resource/base/image/' + template, _read(source_template, source_inputs))
    instances = _safe(target_root, 'config/instances')
    updated_instances, prior_instances = [], []
    if instances.exists():
        shared = shared_schemas(before['task'], before['option'], options)
        schemas, by_options = {}, {}
        for task in tasks:
            keys = tuple(task.get('option', []))
            if keys not in by_options:
                task_options = _options_for([task], options)
                by_options[keys] = (task_options, _default_options(task, task_options))
            schemas[task['name']] = by_options[keys]
        for path in sorted(instances.glob('*.json')):
            relative = path.relative_to(target_root).as_posix()
            _safe(target_root, relative)
            original = _json(_read(path, target_inputs))
            if not isinstance(original, dict):
                raise ValueError('实例配置必须是JSON对象。')
            updated, binding_rows = migrate_instance(
                original, previous=previous, tasks=by_name, old_options=before['option'], schemas=schemas,
                retired=retired_tasks, retired_options=retired_options, shared=shared)
            prior_instances.append((relative, dict(TaskItems=binding_rows)))
            if not _same_json(original, updated):
                updated_instances.append(relative)
                plan_bytes(relative, _encode(updated))
    bindings_path = _safe(target_root, 'recordings/.bindings.json')
    _read(bindings_path, target_inputs)
    old_bindings, binding_raw = _bindings_state(target_root/'recordings')
    _old_interface, old_nodes = _configuration(target_root)
    binding_interface = dict(before, task=list(previous.values()))
    bindings, migrated_bindings = plan_legacy_bindings(target_root, binding_interface, tasks, new_nodes,
                                                      prior_instances, old_bindings, old_nodes)
    if bindings != old_bindings:
        plan_bytes('recordings/.bindings.json', encode_binding_index(bindings, binding_raw))
    report = dict(dry_run=True, applied=False, backup=None, updated_instances=updated_instances,
                  migrated_bindings=migrated_bindings,
                  changes=[dict(path=path, operation='create' if old is None else 'update', sha256=_sha(raw))
                           for path, (raw, old) in plans.items()])
    return report, plans, source_inputs, target_inputs


def sync_task_assets(source_root, target_root, dry_run=True, task_names=None, update_version=False, *, no_backup=False):
    target_root = Path(target_root).resolve()
    report, plans, source_inputs, target_inputs = prepare_task_assets(
        source_root, target_root, task_names, update_version)
    report['dry_run'] = dry_run
    if dry_run:
        return report
    _verify_inputs({**source_inputs, **target_inputs})
    if not plans:
        report['applied'] = True
        return report
    lock_path = _safe(target_root, '.task-assets-sync.lock')
    lock_descriptor = None
    written = []
    try:
        lock_descriptor = os.open(lock_path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
        _verify_inputs({**source_inputs, **target_inputs})
        if not no_backup:
            backup_relative = 'backup/task-assets-' + datetime.now().strftime('%Y%m%d-%H%M%S') + '-' + uuid4().hex[:8]
            backup = _safe(target_root, backup_relative)
            backup.mkdir(parents=True, exist_ok=False)
            report['backup'] = backup_relative
            for relative, (_raw, old) in plans.items():
                if old is not None:
                    path = _safe(target_root, backup_relative + '/' + relative)
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_bytes(old)
            (backup / 'installation.json').write_bytes(_encode(dict(version=1, files=[
                dict(path=relative, existed=old is not None, before_sha256=None if old is None else _sha(old), after_sha256=_sha(raw))
                for relative, (raw, old) in plans.items()])))
        for relative, (raw, old) in plans.items():
            path = _safe(target_root, relative)
            _publish(path, raw, None if old is None else _sha(old))
            written.append((path, raw, old))
        report['applied'] = True
        return report
    except Exception as error:
        for path, raw, old in reversed(written):
            try:
                if path.exists() and _sha(path.read_bytes()) == _sha(raw):
                    if old is None:
                        path.unlink()
                    else:
                        _publish(path, old, _sha(raw))
                elif path.exists():
                    error.add_note('回滚保留了其它程序的新修改：' + str(path))
            except OSError as rollback_error:
                error.add_note('未完成回滚：' + str(rollback_error))
        if report['backup']:
            error.add_note('安装前备份：' + str(target_root / report['backup']))
        raise
    finally:
        if lock_descriptor is not None:
            os.close(lock_descriptor)
            try:
                lock_path.unlink()
            except OSError:
                pass


def main():
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, 'reconfigure'):
            stream.reconfigure(encoding='utf8')
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--source', type=Path, default=Path(__file__).resolve().parents[1])
    parser.add_argument('--target', type=Path, default=Path(__file__).resolve().parents[1])
    parser.add_argument('--apply', action='store_true', help='Write the plan after the runtime frontend is closed.')
    parser.add_argument('--no-backup', action='store_true', help='Skip persistent backups while retaining rollback on write failure.')
    parser.add_argument('--task', action='append', help='Task name; repeat for several tasks. Default: all tasks.')
    parser.add_argument('--update-version', action='store_true', help='Also adopt the source client version during a complete manual upgrade.')
    args = parser.parse_args()
    print(json.dumps(sync_task_assets(args.source, args.target, dry_run=not args.apply, task_names=args.task,
                                    update_version=args.update_version, no_backup=args.no_backup), ensure_ascii=False, indent=2))


if __name__ == '__main__':
    main()
