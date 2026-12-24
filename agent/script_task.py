"""Small native-task actions for saved-script preflight and recovery outcomes.

Maa owns recognition, navigation and input through the project's Pipeline. This
module never drives a second scheduler or restarts/rebinds a controller. A round
pins the saved library file and its hash in memory; the next round resolves the
current binding again. The front end owns bounded process recovery.
"""
import hashlib
from copy import deepcopy
import json
import os
from pathlib import Path
import tempfile
import threading
import time
from window_geometry import prepare_playback_controller, WindowLayoutError
from mouse_input import ENTRY_PRESS_MS
from background_mouse_guard import MouseGuardError
from types import SimpleNamespace
from uuid import UUID, uuid4

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction

from script_library import resolve_recording_reference
from script_studio.model import MAX_FILE_BYTES, RecordingDocument
from task_catalog import custom_parameters
from navigation.catalog import task_routine
from navigation import NavigationError
from navigation.runtime import Navigator
from navigation.stage_view import restore_stage_view, wait_stage_ready, has_standard_view
from task_control import stopping

ROOT = Path(__file__).resolve().parents[1]
RECORDINGS = ROOT / 'recordings'
STATUS_DIRECTORY = ROOT / 'debug/task-runs'
_rounds = {}
_lock = threading.RLock()


class Cancelled(RuntimeError):
    pass


class CaptureUnavailable(RuntimeError):
    pass


class RecordingChanged(ValueError):
    pass


def _parameters(argv):
    value = getattr(argv, 'custom_action_param', {})
    if isinstance(value, str):
        value = json.loads(value)
    if not isinstance(value, dict):
        raise ValueError('脚本任务参数必须是对象。')
    return value


def _key(argv):
    value = getattr(getattr(argv, 'task_detail', None), 'task_id', None)
    if type(value) is not int or value <= 0:
        raise ValueError('缺少原生任务标识。')
    return value


def _check(context, *, force=True):
    if stopping(context, refresh=force):
        raise Cancelled('任务已取消。')


def status_path(parameters):
    ident = parameters.get('run_id') or str(uuid4())
    if not isinstance(ident, str) or str(UUID(ident)) != ident:
        raise ValueError('脚本任务运行标识必须为标准 UUID。')
    expected = STATUS_DIRECTORY / (ident + '.json')
    if (expected.resolve().parent != STATUS_DIRECTORY.resolve()
            or not expected.resolve().is_relative_to(ROOT.resolve())):
        raise ValueError('脚本任务状态目录无效。')
    supplied = parameters.get('status_path')
    if supplied is not None and Path(supplied).resolve() != expected.resolve():
        raise ValueError('脚本任务状态只能保存在本工程调试目录。')
    instance = parameters.get('instance_id', '')
    if not isinstance(instance, str) or len(instance) > 128:
        raise ValueError('脚本任务实例标识无效。')
    return ident, expected, instance


def _new_state(parameters):
    ident, path, instance = status_path(parameters)
    return dict(version=1, run_id=ident, instance_id=instance, status='running', reason='',
                path=path, recording=None, phase=parameters.get('phase'), started_at=time.time())


_PROGRESS_STAGES = frozenset(("answer", "confirmed", "enter", "failure", "loading", "mind",
                              "playback", "retry", "return"))
_PROGRESS_CAUSES = frozenset("""
    activity_error activity_timeout adventure_policy_unavailable adventure_stalled battle_failed
    battle_retry_exhausted battle_return_failed blocked_dialog capture_unavailable
    configuration_or_recording_error input_guard_failed login_requires_attention mind_bag_close_failed
    mind_method_unconfirmed navigation_ambiguous navigation_bag_entry_missing navigation_blocked navigation_budget navigation_timeout
    navigation_transition_failed navigation_unknown navigation_unreachable navigation_unrecognized_dialog
    playback_failed recording_changed stage_paused stage_settings_open sweep_count_unknown sweep_limit
    sweep_target_missing task_failed timeout budget transition_failed unbound_script unknown unreachable
    unrecognized_dialog unrecognized_screen victory_not_observed white_screen window_layout
    window_lost window_connection_lost
""".split())


def emit_progress(job, stage, *, reason='', retries=0, slot=0, run=''):
    """Small, optional stdout notification for the owning queue row. Never send user text."""
    if type(job) is not int or not 0 < job < 2**63 or not isinstance(stage, str) or stage not in _PROGRESS_STAGES:
        return
    if not isinstance(reason, str) or reason not in _PROGRESS_CAUSES:
        reason = ''
    retries = retries if type(retries) is int and 0 <= retries < 2**31 else 0
    slot = slot if type(slot) is int and slot in (1, 2) else 0
    try:
        run = str(UUID(run)) if isinstance(run, str) and run else ''
    except ValueError:
        run = ''
    try:
        print('[task_progress] ' + json.dumps(dict(job=job, stage=stage, retries=retries,
              reason=reason, slot=slot, run=run), separators=(',', ':')), flush=True)
    except (OSError, TypeError, ValueError):
        pass  # A closed log channel cannot decide a task outcome.


def report_stage(state, stage, reason=''):
    emit_progress(state.get('_job'), stage, reason=reason, retries=state.get('failure_retries', 0),
                  slot=state.get('parameters', {}).get('mind_method_slot', 1), run=state.get('_round_id', ''))


def write_status(state, status, reason='', **extra):
    payload = {key: value for key, value in state.items() if key not in ('path', 'recording', 'reference', '_job', '_round_id')}
    payload.update(status=status, reason=reason, updated_at=time.time(), **extra)
    path = state['path']
    path.parent.mkdir(parents=True, exist_ok=True)
    descriptor, temporary = tempfile.mkstemp(prefix='.task-', suffix='.tmp', dir=path.parent)
    try:
        with os.fdopen(descriptor, 'w', encoding='utf8', newline='\n') as stream:
            json.dump(payload, stream, ensure_ascii=False, allow_nan=False)
            stream.write('\n')
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)
    state.update(status=status, reason=reason)
    if status == 'success':
        report_stage(state, 'confirmed')
    elif status in ('fatal', 'failed', 'recoverable'):
        report_stage(state, 'failure', extra.get('navigation_failure') or extra.get('failure_cause') or reason)
    elif reason in ('battle_retry', 'battle_return_retrying', 'battle_failed_returning'):
        report_stage(state, 'retry' if reason == 'battle_retry' else 'return')
    print('[script_task] %s: %s' % (status, reason or '已确认'), flush=True)


def _stop_status(state, status, reason, **extra):
    try:
        write_status(state, status, reason, **extra)
    except Exception as error:
        # Failure to report must still return False to Maa, never count a round.
        print('[script_task] 无法保存失败状态：' + str(error), flush=True)


def inspect_recording(reference, *, pinned=None):
    # 任务内只复用已严格校验的解析结果。每次仍解析绑定、限制文件大小、读取全部字节。
    path = resolve_recording_reference(RECORDINGS, reference, mode='pipeline')
    with path.open('rb') as stream:
        raw = stream.read(MAX_FILE_BYTES + 1)
    if len(raw) > MAX_FILE_BYTES:
        raise ValueError('绑定脚本超过16MiB。')
    digest = hashlib.sha256(raw).hexdigest()
    if pinned is not None:
        if str(path) != pinned['path'] or digest != pinned['sha256']:
            raise RecordingChanged('本轮录制已变化，未继续操作。')
        return pinned
    data = json.loads(raw.decode('utf-8-sig'), parse_constant=lambda _: (_ for _ in ()).throw(ValueError('脚本含非有限数值。')))
    document = RecordingDocument.from_dict(data)
    document.to_dict(strict=True)
    if document.diagnostics:
        raise ValueError('绑定脚本存在操作诊断，请先在脚本工具中修复。')
    if not data['actions']:
        raise ValueError('绑定脚本没有可回放的操作。')
    if min(document.base) != 720:
        raise ValueError('任务脚本必须使用新工程的720基准坐标。')
    if any(action.get('op') == 'scroll' and ('x' in action or 'y' in action) for action in data['actions']):
        raise ValueError('带坐标滚轮尚不支持当前控制器回放。')
    return dict(path=str(path), sha256=digest, base=list(document.base),
                name=data.get('name', path.stem), duration_ms=document.duration_ms)


def capture(context):
    """Retry brief missing frames without issuing any input or changing targets."""
    failure = None
    for attempt in range(3):
        _check(context)
        try:
            controller = context.tasker.controller
            result = controller.post_screencap().wait()
            _check(context)
            if not getattr(result, 'succeeded', False):
                raise CaptureUnavailable('截图作业失败。')
            frame = result.get() if hasattr(result, 'get') else controller.cached_image
            if frame is None or getattr(frame, 'ndim', 0) != 3 or frame.shape[2] < 3:
                raise CaptureUnavailable('控制器没有返回有效截图。')
            return frame
        except Cancelled:
            raise
        except Exception as error:
            failure = error
            _check(context)
            if attempt < 2:
                time.sleep(.2)
    raise CaptureUnavailable('连续三次截图失败。') from failure


def white_frame(frame):
    """Only an almost uniform white client is a positively known Flash fault."""
    if frame is None or getattr(frame, 'ndim', 0) != 3 or min(frame.shape[:2]) < 100:
        return False
    height, width = frame.shape[:2]
    sample = frame[height//20:height-height//20:4, width//20:width-width//20:4, :3]
    return bool((sample >= 248).all(axis=2).mean() >= .995 and sample.std() <= 3)


def confirm_white_screen(context, wait=time.sleep):
    for index in range(3):
        if not white_frame(capture(context)):
            return False
        if index < 2:
            end = time.monotonic() + .2
            while time.monotonic() < end:
                _check(context)
                wait(min(.02, max(0, end-time.monotonic())))
    return True


def _override(context, patch):
    if not context.override_pipeline(patch):
        raise ValueError('Maa拒绝本轮任务参数。')


def begin_round(context, parameters, state, *, frame=None):
    _check(context)
    parameters = deepcopy(parameters)
    if parameters.get('navigation') is not None:
        # The option editor already merges overrides. Read that same native
        # node; do not invent a second options store or a task-name whitelist.
        settings = context.get_node_data(parameters.get('settings_node', '脚本任务设置'))
        for key, value in custom_parameters(settings or {}).items():
            if key in ('exit_mode', 'failure_retry', 'recovery', 'afk_mode','box_speed','box_speed_proof',
                       'mind_method_mode', 'mind_method_slot'):
                parameters[key] = deepcopy(value)
    reference = parameters.get('file', '@task')
    if reference == '@task':
        reference = '@task:' + parameters['task_binding_id']
    playback_node = parameters.get('playback_node')
    if parameters.get('navigation') is not None and isinstance(playback_node, str):
        prepared = custom_parameters(context.get_node_data(playback_node) or {})
        if prepared.get('file') and not parameters.get('expected_recording_file'):
            reference = prepared['file']
    else:
        prepared = {}
    # 托管任务在覆盖中还会携带准备时的绝对路径。保持原任务 ID，避免绑定变化被路径遮蔽。
    binding_id = parameters.get('expected_binding_id') or prepared.get('expected_binding_id')
    if binding_id:
        reference = '@task:' + binding_id
    try:
        recording = inspect_recording(reference)
    except (OSError, ValueError) as error:
        if binding_id:
            raise RecordingChanged('任务绑定或录制在准备后已改变，未开始导航。') from error
        raise
    if binding_id and prepared.get('expected_sha256') and Path(prepared['file']).name != Path(recording['path']).name:
        raise RecordingChanged('任务绑定在准备后已变更，未开始导航。')
    if prepared.get('expected_sha256') is not None and prepared['expected_sha256'] != recording['sha256']:
        raise RecordingChanged('本轮脚本在任务准备后已修改，未开始导航。')
    filename = Path(recording['path']).name
    expected_file = parameters.get('expected_recording_file')
    expected_hash = parameters.get('expected_recording_sha256')
    if expected_file is not None or expected_hash is not None:
        if expected_file != filename or expected_hash != recording['sha256']:
            raise RecordingChanged('本轮绑定或脚本已修改，自动恢复不会切换到另一份录制。')
    state.update(recording=recording, reference=reference, recording_file=filename,
                 recording_sha256=recording['sha256'], parameters=parameters,
                 failure_retries=0, battle_failed=False, victory_observed=False)
    policy = parameters.get('failure_retry', {})
    afk = parameters.get('afk_mode', False)
    if type(afk) is not bool:
        raise ValueError('挂机模式必须为布尔值。')
    if afk:
        policy = dict(enabled=True, max_retries=-1)
    if not isinstance(policy, dict) or type(policy.get('enabled', False)) is not bool:
        raise ValueError('失败自动重试配置无效。')
    retries = policy.get('max_retries', 3)
    if isinstance(retries, str) and retries.isascii() and retries.isdecimal():
        retries = int(retries)
    if type(retries) is not int or not (0 <= retries <= 20 or afk and retries == -1):
        raise ValueError('每轮失败重试次数必须为0～20；0表示不自动重开。')
    state['failure_retry'] = dict(enabled=afk or policy.get('enabled', False) and retries > 0, max_retries=retries)
    routes = parameters.get('routes', {})
    mode = parameters.get('exit_mode', next(iter(routes), None))
    if parameters.get('round_flow') and mode not in ('recorded_return', 'battle_only'):
        raise ValueError('请选择该任务支持的脚本完成方式。')
    if routes and mode not in routes:
        raise ValueError('请选择该任务支持的脚本完成方式。')
    if prepare_playback_controller(context.tasker.controller, recording['base']):
        frame = None
    # 结算尺寸前先把截图缩放定死：窗口尺寸随盒子走，靠缩放统一到短边 720，
    # 下面的 roi 和录制脚本才不用跟着窗口大小变。
    # 不再改 controller 截图尺寸（会和 MFA 停任务时的配置恢复抢写），
    # 改成按实际帧尺寸重算 pipeline 的 roi，见 adventure.rescale_pipeline。
    from view_scale import ensure_view_scale

    ensure_view_scale(context.tasker.controller, frame=frame)
    frame = capture(context) if frame is None else frame
    height, width = frame.shape[:2]
    if min(height, width) != 720:
        raise WindowLayoutError(f'任务启动时收到的截图为 {width}×{height}，导航要求截图短边为 720。'
                                '请检查所选盒子窗口和控制器的截图缩放设置，然后重新连接。')
    # The bound script's one-time preparation precedes recognition: a distorted
    # map may otherwise fail before BattlePlay can ever perform its adaptation.
    playback = dict(file=recording['path'], expected_sha256=recording['sha256'],
                    strict_task=True, expected_short_side=720, expected_base=recording['base'], speed=1,
                    result_guard=None, box_speed_proof=None)
    if binding_id:
        playback['expected_binding_id'] = binding_id
    from box_speed import validate_speed
    speed=validate_speed(parameters.get('box_speed',1))
    if speed==2:
        proof=parameters.get('box_speed_proof')
        if not isinstance(proof,dict) or proof.get('state')!='ready' or proof.get('speed')!=2:
            raise ValueError('盒子倍速尚未确认，未开始脚本回放。')
        playback.update(speed=2,box_speed_proof=deepcopy(proof))
    if not isinstance(playback_node, str) or not playback_node:
        raise ValueError('任务缺少脚本回放节点配置。')
    patch = {playback_node: {'action': {'param': {'custom_action_param': playback}}}}
    if parameters.get('navigation'):
        target = parameters['navigation']['target_node']
        # Always derive from the base dwell: retries/tasks may inherit an
        # already-scaled node. Native navigation does not use playback speed.
        is_map_entry = parameters['navigation']['kind'] == 'stage'
        # Native repeats share the verified point and finish before the single
        # post-delay/hover cleanup. Bounty entries remain single presses.
        patch[target] = {'action': {'type': 'LongPress', 'param': {'duration': ENTRY_PRESS_MS // speed}},
                         'repeat': 2 if is_map_entry else 1, 'repeat_delay': 50 if is_map_entry else 0}
    completion = parameters.get('completion_node')
    if completion is not None:
        dispatch = parameters.get('completion_dispatch_node')
        if not isinstance(completion, str) or not isinstance(dispatch, str) or not context.get_node_data(completion):
            raise ValueError('共享任务缺少本轮完成入口。')
        patch[dispatch] = {'next': [completion]}
    guard = parameters.get('result_guard')
    if guard is not None:
        default_next = (['Round_PlayDone'] if parameters.get('round_flow') else
                        [parameters['route_node']] if parameters.get('route_node') else
                        context.get_node_data(playback_node).get('next', []))
        # Always reset the branch and explicitly clear a previous monitor.
        # With retries disabled, playback sends only recorded input; native
        # result/return recognition resumes after playback finishes.
        patch[playback_node]['next'] = deepcopy(default_next)
        if state['failure_retry']['enabled']:
            playback['result_guard'] = deepcopy(guard)
            playback['result_guard']['default_next'] = deepcopy(default_next)
    if routes:
        route_node = parameters.get('route_node')
        targets = routes[mode]
        if not isinstance(route_node, str) or not isinstance(targets, list) or not all(isinstance(n, str) for n in targets):
            raise ValueError('任务完成路线配置无效。')
        patch[route_node] = {'next': targets}
    _override(context, patch)
    write_status(state, 'running', 'round_started', file=Path(recording['path']).name, exit_mode=mode)
    return frame


def _navigator(context, state, *, targets=None, frame=None):
    routine = task_routine(context, state['parameters'], targets=targets)
    return Navigator(context, routine, capture=lambda: capture(context),
        check=lambda: _check(context, force=False), input_check=lambda: _check(context), frame=frame,
        log=lambda message: print('[navigation] ' + message, flush=True))


def check_recording(state):
    try:
        inspect_recording(state['reference'], pinned=state['recording'])
    except (OSError, ValueError) as error:
        raise RecordingChanged('本轮录制已改变或不可用，已停止。') from error


def navigate_round(context, state, navigator=None):
    _check(context)
    check_recording(state)
    navigator = navigator or _navigator(context, state)
    try:
        return navigator.run()
    except NavigationError as error:
        parameters = state['parameters']
        navigation = parameters.get('navigation', {})
        # A map can keep its dragged position between ordinary rounds too.
        # Viewport restoration is navigation, independent of process restart.
        if error.reason == 'unreachable' and navigation.get('kind') == 'stage':
            target = navigation.get('target_node')
            if not has_standard_view(target) and wait_stage_ready(context,navigator,target):
                try:
                    return navigator.run()
                except NavigationError as settled:
                    # The wait may have ended on a temporary icon or modal.
                    # Reuse the same budget and still allow guarded scrolling
                    # when re-localization finds the icon off-screen again.
                    if settled.reason != 'unreachable':
                        raise
            if restore_stage_view(context,navigator,target):
                return navigator.run()
        raise


def return_targets(state):
    if state['parameters'].get('navigation', {}).get('kind') == 'arena':
        return ['arena', 'task_destination']
    allowed = ['map']
    if state['parameters'].get('navigation', {}).get('kind') == 'stage':
        allowed.append('task_destination')
    return allowed


def confirm_return(context, state, navigator=None):
    allowed = return_targets(state)
    actual = (navigator._identify(allowed) if navigator is not None else
              _navigator(context, state, targets=allowed).locate())
    if actual not in allowed:
        # A revival prompt may arrive after the native map candidate matched.
        # Preserve the failed round and finish its bounded decline/return flow.
        if (state.get('battle_failed') and actual in ('revive_prompt', 'challenge_failed')
                and recover_failed_return(context, state)):
            return
        raise NavigationError('尚未确认返回地图，本轮未计次。', reason='transition_failed')


def retry_failed_round(context, state, node_name=None, navigator=None):
    _check(context)
    if not state.get('battle_failed'):
        raise ValueError('没有已确认的挑战失败，不执行失败重试。')
    confirm_return(context, state, navigator)
    policy = state['failure_retry']
    if not policy['enabled']:
        destination = '对手列表' if state['parameters'].get('navigation', {}).get('kind') == 'arena' else '地图'
        write_status(state, 'fatal', 'battle_failed', message=f'挑战失败，已返回{destination}。失败自动重试已关闭，本轮未计次。')
        return False
    if policy['max_retries'] != -1 and state['failure_retries'] >= policy['max_retries']:
        write_status(state, 'fatal', 'battle_retry_exhausted', message='挑战失败重试次数已用尽，本轮未计次。')
        return False
    next_node = state['parameters'].get('navigation_entry')
    if node_name is not None and (not isinstance(next_node, str) or not next_node
                                 or not context.override_next(node_name, [next_node])):
        raise ValueError('缺少本轮导航重试入口。')
    state['failure_retries'] += 1
    state['battle_failed'] = False
    write_status(state, 'running', 'battle_retry',
        message=f"失败轮次未计次，开始第{state['failure_retries']}次重试。",
        failure_retries=state['failure_retries'])
    return True


def recover_failed_return(context, state):
    """Retry only the recognized defeat-to-map edge, never general navigation."""
    # The original Pipeline already attempted one click; allow two more.
    remaining = 2 - state.get('return_recovery_attempts', 0)
    if remaining <= 0:
        return False
    navigator = _navigator(context, state, targets=return_targets(state))
    navigator.only_actions = ['Result_DeclineRevive', 'Result_FailedReturn']
    navigator.routine['actions']['Result_DeclineRevive']['attempts'] = 1
    navigator.routine['actions']['Result_FailedReturn']['attempts'] = remaining
    navigator.routine['actions']['Result_FailedReturn']['timeout_ms'] = 1500
    navigator.routine.update(max_steps=remaining+1, max_seconds=25, settle_ms=1000)
    checked_step = -1
    def check():
        nonlocal checked_step
        _check(context)
        # Navigator increments steps before dispatch, so verify the pinned
        # recording initially and before every additional input attempt.
        if checked_step != navigator.steps:
            check_recording(state)
            checked_step = navigator.steps
    navigator.check = check
    write_status(state, 'running', 'battle_return_retrying',
                 message=f'返回地图确认超时，开始受保护的返回重试，最多追加{remaining}次。')
    try:
        navigator.run()
        return True
    except (NavigationError, TimeoutError) as error:
        if isinstance(error, NavigationError) and error.reason in ('blocked', 'ambiguous', 'unrecognized_dialog'):
            raise
        print('[script_task] 返回地图恢复未完成：' + str(error), flush=True)
        return False
    finally:
        state['return_recovery_attempts'] = state.get('return_recovery_attempts', 0) + navigator.attempts.get('Result_FailedReturn', 0)


def managed_failure_restart(state):
    management = state.get('parameters', {}).get('game_management')
    return isinstance(management, dict) and management.get('restart_on_failure') is True


def stop_unrecognized_dialog(context, state, phase):
    """Hand off a terminal unknown dialog without treating the round as complete."""
    _check(context)
    if state.get('recording') is not None:
        check_recording(state)
    _check(context)
    if (state.get('phase') == 'begin' and state.get('recording') is not None
            and managed_failure_restart(state)):
        write_status(state, 'recoverable', 'task_failed', navigation_failure='unrecognized_dialog',
                     failure_phase=phase, message='弹窗识别失败，本轮未计次；交由游戏管理重启后继续。')
    else:
        write_status(state, 'fatal', 'unrecognized_dialog', message='弹窗识别失败，本轮未计次。')
    return False


def stop_capture_failure(context, state, phase, error):
    """Report persistent capture failure without claiming the HWND disappeared."""
    _check(context)
    if state.get('recording') is not None:
        check_recording(state)
    _check(context)
    if (state.get('phase') == 'begin' and state.get('recording') is not None
            and managed_failure_restart(state)):
        write_status(state, 'recoverable', 'task_failed', failure_cause='capture_unavailable',
                     failure_phase=phase, message='持续截图失败，本轮未计次；交由游戏管理重启后继续。')
    else:
        write_status(state, 'fatal', 'capture_unavailable', message=str(error))
    return False


def exhausted_battle_reason(state):
    """Only terminal battle failure may hand the current round to process recovery."""
    policy = state['failure_retry']
    if not policy['enabled']:
        return 'battle_failed'
    if policy['max_retries'] != -1 and state['failure_retries'] >= policy['max_retries']:
        return 'battle_retry_exhausted'
    return None


def mark_battle_failure(state):
    if not state.get('battle_failed'):
        state['return_recovery_attempts'] = 0
    state['battle_failed'] = True
    reason = exhausted_battle_reason(state)
    if reason and managed_failure_restart(state):
        write_status(state, 'recoverable', reason,
                     message='挑战失败且游戏内重试已关闭或次数已用尽；重启后继续本轮，本轮未计次。')
        return False
    write_status(state, 'running', 'battle_failed_returning',
                 message='识别到挑战失败，已停止录制；本次失败不计入次数。')
    return True


def enter_stage(context, state, navigator):
    """Bound missed entries and unknown frames; a visible loader may take any duration."""
    flow = state['parameters']['round_flow']
    target = state['parameters']['navigation']['target_node']
    scene = flow['scene_node']
    report_stage(state, 'enter')
    for attempt in range(3):
        navigate_round(context, state, navigator)
        if not navigator.perform(target, center=True):
            raise NavigationError('进关操作未确认。', reason='transition_failed')
        # The map navigation budget ends with its click. A confirmed loading
        # screen has no navigation work to do and remains manually cancellable.
        navigator.deadline = None
        window = flow.get('load_timeout_ms', 15000) / 1000
        end = navigator.clock() + window
        loading = False
        loading_probe_at = 0.0
        pending_frames = 0
        unknown_frames = 0
        resumed = False
        while True:
            navigator._check()
            frame_started = navigator.clock()
            # Shared gameplay controls own the same-frame modal guard. There
            # is no background/name check for the selected stage after entry.
            ready = navigator.recognize(scene).hit
            if not ready:
                # A fresh, guarded map entry proves the click did not leave
                # the map. Retry now instead of waiting out a loading timeout.
                # Keep one quick retry, but reserve the final click until the
                # loading window has elapsed. Three rapid clicks can all land
                # while the game is still finishing its previous transition.
                if not loading and attempt == 0 and navigator.recognize(target).hit:
                    navigator.log('点击后仍在原入口，使用当前截图重试进关。')
                    break
                if navigator._modal_state() or navigator.recognize('Result_FailedClear').hit:
                    return False
            if navigator.recognize('Bounty_StageSettings').hit:
                write_status(state, 'fatal', 'stage_settings_open')
                return False
            if navigator.recognize('Bounty_StagePause').hit:
                resume = flow.get('resume_node')
                if not resume or resumed or not navigator.recognize(resume).hit:
                    write_status(state, 'fatal', 'stage_paused')
                    return False
                if not navigator.perform(resume):
                    raise NavigationError('恢复关卡暂停失败。', reason='transition_failed')
                resumed = True
                continue
            if ready:
                return True
            if navigator.recognize('Nav_BlockedDialog').hit:
                raise NavigationError('进关被登录或其他提示阻断。', reason='blocked')
            pending_frames += 1
            # Keep the first two frames fast. While waiting, still check controls,
            # pause and blockers every frame. Only repeat the loading OCR when
            # due, and always refresh it before deciding the wait expired.
            now = navigator.clock()
            probe = now >= loading_probe_at if loading else pending_frames % 5 == 3
            if now >= end or probe:
                visible = navigator.recognize('Nav_StageLoading').hit
                if visible:
                    if not loading:
                        report_stage(state, 'loading')
                        navigator.log('进关读条仍在加载，等待进入战斗，可手动停止。')
                    unknown_frames = 0
                    end = navigator.clock() + window
                    loading_probe_at = navigator.clock() + 2.0
                loading = visible
            if loading:
                # Short loading flashes often clear on the next frame. Limit the
                # start-to-start interval instead of adding a full delay to slow captures.
                spent = (navigator.clock() - frame_started) * 1000
                if pending_frames <= 20:
                    # 200, 400, 600, then 800 ms for a sustained loading screen.
                    interval = min(800, 200 * max(1, pending_frames - 2))
                    delay = max(200, interval - spent)
                else:
                    delay = max(800, 1000 - spent)
                navigator.refresh_after_wait(delay)
                continue
            if navigator.clock() >= end:
                if attempt < 2 and navigator.recognize(target).hit:
                    navigator.log('进关等待超时，入口仍在，使用当前截图完成剩余进关重试。')
                    break
                unknown_frames += 1
                if unknown_frames >= 3:
                    raise NavigationError('进关后未识别到通用战斗界面或加载读条。', reason='transition_failed')
            navigator.refresh_after_wait(200)


def finish_round(context, state, navigator):
    """The successful path only verifies the return; misses share one recovery."""
    allowed = return_targets(state)
    navigator.routine['targets'] = allowed
    navigator.deadline = navigator.clock() + 60
    navigator.attempts.clear()
    navigator.routine['actions']['Result_FailedReturn'].update(attempts=3, verify_ms=1500)
    navigator.routine['actions']['Nav_SettingsReturn'].update(attempts=2, timeout_ms=1500, verify_ms=1500)
    # Arena playback may end during the last attack animation. Only a
    # recognized battle can use this short, observation-only grace period.
    settlement_deadline = navigator.clock() + 4
    while True:
        navigator._check()
        current = navigator._identify(allowed)
        if current in allowed:
            if state.get('revival_observed'):
                raise NavigationError('曾观察到复活提示但尚未确认战败，未计次。', reason='transition_failed')
            if (requires_victory(state) and not state.get('victory_observed')
                    and not state.get('battle_failed')):
                return missing_victory(state)
            confirm_return(context, state, navigator)
            return True
        if not recover_round_return(state, navigator, settlement_deadline):
            return False


def recover_round_return(state, navigator, settlement_deadline):
    """A missed return alone enables bounded, same-frame recovery candidates."""
    current = navigator._identify(['challenge_failed', 'challenge_succeeded', 'settings_menu'])
    if current == 'revive_prompt':
        navigator._execute('Result_DeclineRevive')
    elif current == 'challenge_failed':
        state['revival_observed'] = False
        if not state.get('battle_failed') and not mark_battle_failure(state):
            return False
        navigator._execute('Result_FailedReturn')
    elif current == 'challenge_succeeded':
        state['victory_observed'] = True
        navigator._execute('Result_SucceededReturn')
    elif current == 'settings_menu':
        if requires_victory(state):
            return missing_victory(state)
        # A recording may have opened this menu but missed its final click.
        # Both exit modes reuse the guarded button and post-click verification.
        navigator._execute('Nav_SettingsReturn')
    elif navigator.recognize('Nav_BlockedDialog').hit:
        raise NavigationError('返回地图被其他提示阻断。', reason='blocked')
    elif requires_victory(state):
        remaining = settlement_deadline - navigator.clock()
        if remaining > 0 and navigator.recognize(state['parameters']['round_flow']['scene_node']).hit:
            navigator.refresh_after_wait(min(2000, remaining * 1000))
            return True
        return missing_victory(state)
    elif navigator.recognize('Bounty_OpenSettings').hit:
        if navigator.attempts.get('Bounty_OpenSettings', 0) >= 2:
            raise NavigationError('回放后已两次点击副本设置，仍停在副本画面，未能返回地图。', reason='transition_failed')
        navigator.attempts['Bounty_OpenSettings'] = navigator.attempts.get('Bounty_OpenSettings', 0) + 1
        if not navigator.perform('Bounty_OpenSettings', center=True):
            raise NavigationError('打开设置菜单失败。', reason='transition_failed')
        # The gear can remain visible during the transition. Give the menu
        # time to appear before another click, and reuse the resulting frame.
        navigator.wait_for(['Nav_SettingsMenu'], 1500)
    else:
        navigator.refresh_after_wait(200)
    return True


def requires_victory(state):
    return state['parameters'].get('round_flow', {}).get('require_victory', False)


def missing_victory(state):
    write_status(state, 'failed', 'victory_not_observed',
                 message='脚本播放结束但未确认挑战成功，本轮未计次，保留当前界面。')
    return False


def switch_mind_method(state, navigator):
    slot = state['parameters'].get('mind_method_slot', 1)
    if type(slot) is not int or slot not in (1, 2):
        raise ValueError('目标心法必须是第一或第二心法。')
    suffix, label = ('First', '第一心法') if slot == 1 else ('Second', '第二心法')
    # Visiting the bag has its own destination and retry budget. Share the
    # current image on entry; bag inputs invalidate the stage's old matches.
    routine = dict(navigator.routine, kind='screen', targets=['profile'], destination='profile')
    visit = Navigator(navigator.context, routine, capture=navigator.capture, check=navigator.check,
                      input_check=navigator.input_check, log=navigator.log, clock=navigator.clock,
                      wait=navigator.wait, frame=navigator.image)
    visit.before_input = navigator.before_input
    navigator.invalidate()
    visit.run()
    select = 'Nav_SelectMind' + suffix
    confirmed = False
    for attempt in range(2):
        if not visit.recognize(select).hit:
            break
        visit.log(('切换至' if attempt == 0 else '未确认选中，重试切换至') + label)
        visit.perform(select)
        confirmed = visit.recognize('Nav_Mind' + suffix + 'Active').hit
        if confirmed:
            break
    close = 'Nav_Close_profile'
    closed = visit.recognize(close).hit and visit.perform(close)
    if confirmed and closed:
        return True
    message = (label + '已选中，背包未能关闭。' if confirmed else
               '未确认选中' + label + '，请检查该角色是否已解锁目标心法。')
    visit.log(message)
    write_status(state, 'fatal', 'mind_bag_close_failed' if confirmed else 'mind_method_unconfirmed', message=message)
    return False


def run_compact_round(context, parameters, state, node_name):
    # Pipeline's entry recognition already captured this frame. No input has
    # occurred since; use it for recording layout and navigation preflight.
    frame = context.tasker.controller.cached_image
    frame = begin_round(context, parameters, state, frame=frame)
    navigator = _navigator(context, state, frame=frame)
    del frame  # Navigator is the sole owner of the reusable observation.
    navigator.before_input = lambda: check_recording(state)
    parameters = state['parameters']
    flow = parameters['round_flow']
    repeat = flow.get('repeat_node')
    if repeat:
        limit = context.get_node_data(repeat).get('max_hit', 1)
        if state['parameters'].get('afk_mode') or limit == -1:
            limit = 4294967295
        if type(limit) is not int or not 1 <= limit <= 4294967295:
            raise ValueError('刷取次数无效。')
        _override(context, {node_name: {'max_hit': limit}})
    mode = parameters.get('mind_method_mode', 'off')
    if mode not in ('off', 'task_start', 'before_entry'):
        raise ValueError('战前心法检查方式无效。')
    first_entry = (mode == 'task_start' and not parameters.get('skip_task_start_mind')
                   and context.get_hit_count(node_name) <= 1)
    while True:
        state['victory_observed'] = False
        navigator.routine['targets'] = ['task_destination']
        navigator.deadline = None
        navigator.attempts.clear()
        navigator.steps = 0
        if first_entry or mode == 'before_entry':
            report_stage(state, 'mind')
            if not switch_mind_method(state, navigator):
                return False
            if first_entry:
                state['task_start_mind_confirmed'] = True
                first_entry = False
        if enter_stage(context, state, navigator):
            # Reuse the existing action implementation in this Agent. Native
            # run_action fabricates recognition id 0, which cannot construct a
            # CustomAction callback in MaaFramework 5.12.3. All its controller
            # jobs still use Maa; no second player or input owner is created.
            play = parameters['playback_node']
            navigator.deadline = None  # recording length is not navigation time
            navigator.invalidate()
            from battle_player import BattlePlay
            report_stage(state, 'playback')
            played = BattlePlay().run_managed(context, SimpleNamespace(node_name=play,
                custom_action_param=custom_parameters(context.get_node_data(play))))
            if not played:
                _check(context)
                return fail_round(context, state, 'playback_failed')
            # get_node_data returns normalized NodeAttr objects on the native
            # SDK, while source overrides use strings. Preserve an observed
            # result even if releasing a held mouse button already returned.
            branch = [link.get('name') if isinstance(link, dict) else link
                      for link in context.get_node_data(play).get('next', [])]
            if 'Result_MonitorStopped' in branch:
                write_status(state, 'fatal', 'blocked_dialog')
                return False
            if 'Result_MonitorUnrecognizedDialog' in branch:
                return stop_unrecognized_dialog(context, state, 'battle_monitor')
            if 'Result_Failed' in branch and not mark_battle_failure(state):
                return False
            state['revival_observed'] = 'Result_RevivePrompt' in branch
            state['victory_observed'] = 'Result_Succeeded' in branch
        elif state['status'] != 'running':
            return False
        report_stage(state, 'return')
        if not finish_round(context, state, navigator):
            return False
        if state.get('battle_failed'):
            if not retry_failed_round(context, state, navigator=navigator):
                return False
            continue
        write_status(state, 'success')
        return True


def fail_round(context, state, reason, node_name=None):
    _check(context)
    if state.get('recording') is not None:
        try:
            check_recording(state)
        except RecordingChanged:
            write_status(state, 'fatal', 'recording_changed')
            return False
    if (node_name and state.get('battle_failed') and state.get('parameters', {}).get('navigation')
            and recover_failed_return(context, state)):
        # Reuse the existing map/retry checkpoint. It alone consumes a battle
        # retry and resumes this round's navigation, never the brush counter.
        return retry_failed_round(context, state, node_name)
    if confirm_white_screen(context):
        write_status(state, 'recoverable', 'white_screen')
    elif state.get('battle_failed') and managed_failure_restart(state):
        write_status(state, 'recoverable', 'battle_return_failed',
                     message='已确认战败，但返回流程已失败；交由游戏管理重启后继续本轮，本轮未计次。')
    elif managed_failure_restart(state):
        # A normal task may exhaust its own navigation/return fallbacks without
        # a battle defeat. Locate first so positively identified blockers stop;
        # exhausted unknown frames are handed off by the common failure handler.
        _navigator(context, state).locate()
        write_status(state, 'recoverable', 'task_failed',
                     message='任务流程已宣告失败，当前场景已核验；重启后继续本轮，本轮未计次。')
    else:
        write_status(state, 'fatal', reason or 'unrecognized_screen')
    return False


@AgentServer.custom_action('script_task_state')
class ScriptTaskState(CustomAction):
    def run(self, context, argv):
        state, key = None, None
        terminal = False
        try:
            parameters = _parameters(argv)
            key = _key(argv)
            phase = parameters.get('phase')
            if phase == 'begin':
                state = _new_state(parameters)
                state['_job'] = key
                # Native max_hit may repeat a round under a single checkpoint ID.
                # Distinguish those completions while deduplicating the same callback.
                state['_round_id'] = str(uuid4())
                with _lock:
                    _rounds[key] = state
                if parameters.get('round_flow'):
                    terminal = True
                    return run_compact_round(context, parameters, state, argv.node_name)
                begin_round(context, parameters, state)
                return True
            with _lock:
                state = _rounds.get(key)
            if state is None:
                raise ValueError('缺少本轮初始化状态。')
            _check(context)
            if phase == 'navigate':
                navigate_round(context, state)
                return True
            if phase == 'battle_failure':
                result = mark_battle_failure(state)
                terminal = not result
                return result
            if phase == 'retry_after_failure':
                retry = retry_failed_round(context, state, argv.node_name)
                terminal = not retry
                return retry
            terminal = True
            if phase in ('success', 'ready'):
                if phase == 'success' and state.get('battle_failed'):
                    raise ValueError('挑战失败未结束，不得计为成功。')
                if phase == 'success' and state['parameters'].get('navigation') is not None:
                    confirm_return(context, state)
                write_status(state, phase)
                return True
            if phase == 'fatal':
                write_status(state, 'fatal', str(parameters.get('reason') or 'blocked_dialog'))
                return False
            if phase == 'unrecognized_dialog':
                return stop_unrecognized_dialog(context, state, 'battle_monitor')
            if phase == 'failure':
                result = fail_round(context, state, str(parameters.get('reason') or 'unrecognized_screen'), argv.node_name)
                terminal = not result
                return result
            raise ValueError('未知脚本任务检查点。')
        except Cancelled:
            terminal = True
            if state is not None:
                _stop_status(state, 'cancelled', 'user_cancelled')
            return False
        except MouseGuardError as error:
            terminal = True
            if state is not None:
                if context.tasker.stopping:
                    _stop_status(state, 'cancelled', 'user_cancelled', message=str(error))
                else:
                    _stop_status(state, 'fatal', 'input_guard_failed', message=str(error))
            return False
        except (CaptureUnavailable, RecordingChanged) as error:
            terminal = True
            reason = 'capture_unavailable' if isinstance(error, CaptureUnavailable) else 'recording_changed'
            if state is not None and isinstance(error, CaptureUnavailable):
                try:
                    return stop_capture_failure(context, state, phase, error)
                except Cancelled:
                    _stop_status(state, 'cancelled', 'user_cancelled')
                except RecordingChanged as changed:
                    _stop_status(state, 'fatal', 'recording_changed', message=str(changed))
                except Exception as failure:
                    _stop_status(state, 'fatal', 'configuration_or_recording_error', message=str(failure))
            elif state is not None:
                _stop_status(state, 'fatal', reason, message=str(error))
            return False
        except WindowLayoutError as error:
            terminal = True
            if state is not None:
                _stop_status(state, 'fatal', 'window_layout', message=str(error))
            return False
        except (NavigationError, TimeoutError) as error:
            terminal = True
            if state is not None:
                reason = getattr(error, 'reason', 'timeout')
                if reason == 'unrecognized_dialog':
                    try:
                        return stop_unrecognized_dialog(context, state, phase)
                    except Cancelled:
                        _stop_status(state, 'cancelled', 'user_cancelled')
                    except RecordingChanged as changed:
                        _stop_status(state, 'fatal', 'recording_changed', message=str(changed))
                    except Exception as failure:
                        _stop_status(state, 'fatal', 'configuration_or_recording_error', message=str(failure))
                    return False
                if (state.get('phase') == 'begin'
                        and (phase in ('navigate', 'failure', 'retry_after_failure', 'success')
                             or phase == 'begin' and parameters.get('round_flow'))
                        and managed_failure_restart(state)
                        and reason in ('transition_failed', 'budget', 'unreachable', 'timeout', 'unknown')):
                    # Unknown frames never receive guessed input. After bounded
                    # locating fails, the host may restart its verified process
                    # and retry this round, with a separate three-restart budget.
                    # Login/ready, blocked and ambiguous outcomes remain fatal.
                    _stop_status(state, 'recoverable', 'task_failed', navigation_failure=reason,
                                 failure_phase=phase, message=str(error) + ' 本轮流程已失败，交由游戏管理重启后继续；本轮未计次。')
                else:
                    _stop_status(state, 'fatal', 'navigation_' + reason, message=str(error))
            return False
        except Exception as error:
            terminal = True
            print('[script_task] 已停止：' + str(error), flush=True)
            if state is not None:
                _stop_status(state, 'fatal', 'configuration_or_recording_error', message=str(error))
            return False
        finally:
            if terminal and key is not None:
                with _lock:
                    _rounds.pop(key, None)
