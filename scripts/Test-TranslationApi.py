"""Acceptance checks for a running, test-owned Local Translator instance."""

import argparse
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import ctypes
from ctypes import wintypes
from http.client import HTTPConnection
from itertools import product
import json
from pathlib import Path
import re
import socket
import struct
import subprocess
import time


PATH = '/v3/projects/local:translateText'
GLOBAL_PATH = '/v3/projects/local/locations/global:translateText'
PIPE = r'\\.\pipe\LocalTranslator.Control.v1'
HAN = re.compile(r'[\u3400-\u9fff]')
INVALID = (400, 'INVALID_ARGUMENT', 'INVALID_TRANSLATION_REQUEST')
UNAVAILABLE = (503, 'UNAVAILABLE', 'TRANSLATION_SERVICE_UNAVAILABLE')
DEADLINE = (504, 'DEADLINE_EXCEEDED', 'TRANSLATION_DEADLINE_EXCEEDED')
CANCELLED = (499, 'CANCELLED', 'SERVICE_FORCE_STOPPED')


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def request(port, contents=None, *, path=PATH, source='en', target='zh-CN'):
    payload = None
    method = 'GET'
    if contents is not None:
        method = 'POST'
        payload = {'contents': contents, 'mimeType': 'text/plain'}
        if source is not None:
            payload['sourceLanguageCode'] = source
        if target is not None:
            payload['targetLanguageCode'] = target
        payload = json.dumps(payload).encode('utf-8')
    connection = HTTPConnection('127.0.0.1', port, timeout=630)
    start = time.perf_counter()
    try:
        connection.request(method, path, payload, {'Content-Type': 'application/json'})
        response = connection.getresponse()
        raw = response.read()
        return response.status, json.loads(raw), time.perf_counter() - start
    finally:
        connection.close()


def translations(response, count):
    code, body, _ = response
    require(code == 200, f'Expected 200, received {code} {body}')
    rows = body.get('translations', [])
    require(len(rows) == count, f'Expected {count} translations, received {body}')
    for row in rows:
        value = row.get('translatedText')
        require(isinstance(value, str) and bool(HAN.search(value)), f'Expected Chinese text, received {row}')
    return rows


def error(response, expected):
    code, status, reason = expected
    actual_code, body, _ = response
    payload = body.get('error', {})
    require(actual_code == code and payload.get('code') == code and payload.get('status') == status,
            f'Expected HTTP {code} {status}, received HTTP {actual_code} {body}')
    require(bool(payload.get('message')), f'Missing error message in {body}')
    require(any(item.get('@type') == 'type.googleapis.com/google.rpc.ErrorInfo' and item.get('reason') == reason
                for item in payload.get('details', [])), f'Expected reason {reason}, received {body}')


def control(command):
    deadline = time.monotonic() + 5
    while True:
        try:
            pipe = open(PIPE, 'r+b', buffering=0)
            break
        except OSError:
            if time.monotonic() >= deadline:
                raise
            time.sleep(0.05)
    with pipe:
        pipe.write(json.dumps({'command': command}).encode('utf-8') + b'\n')
        return json.loads(pipe.readline())


def smoke(port):
    status, health, _ = request(port, path='/health')
    require(status == 200 and health.get('status') == 'ok', f'Expected healthy API, received {status} {health}')
    print('Health:', health, flush=True)
    rows = translations(request(port, ['Hello!']), 1)
    require(any(word in rows[0]['translatedText'] for word in ('你好', '您好', '哈喽', '嗨')),
            f'Unexpected greeting: {rows}')
    sentences = ['The elephant is eating leaves.', 'We will ride a bicycle.', 'The apples are on the table.']
    markers = ['象', '自行车', '苹果']
    rows = translations(request(port, sentences, path=GLOBAL_PATH, source=None), len(sentences))
    for row, marker in zip(rows, markers):
        require(marker in row['translatedText'], f'Unexpected translation or input order: {rows}')
        require(row.get('detectedLanguageCode') == 'en', f'Expected detected English: {row}')
    error(request(port, ['Hello'], target=None), INVALID)
    error(request(port, []), INVALID)
    error(request(port, ['A long sentence. ' * 8192]), INVALID)
    print('Single sentence, global endpoint, text order, automatic detection, and invalid input passed.', flush=True)


def corpus():
    subjects = ['The teacher', 'The doctor', 'The farmer', 'The guide', 'My sister', 'Our neighbor',
                'The mechanic', 'The musician', 'The baker', 'The gardener']
    actions = ['found an apple', 'carried an umbrella', 'read a newspaper', 'painted a picture', 'bought a bicycle',
               'repaired a lamp', 'followed a butterfly', 'folded a blanket', 'opened a letter', 'packed a suitcase']
    markers = ['苹果', '伞', '报', '画', '自行车', '灯', '蝴蝶', '毯', '信', '箱']
    times = ['this morning', 'after breakfast', 'before sunset', 'during the festival', 'yesterday',
             'last night', 'before the meeting', 'on Sunday', 'last winter', 'on the way home']
    places = ['near the station', 'by the river', 'in the village']
    for subject, when, where, action in product(subjects, times, places, range(len(actions))):
        yield f'{subject} {actions[action]} {where} {when}.', markers[action]


def pressure(port, workers, count, batch_size, report):
    entries = list(corpus())[:count]
    require(len({sentence for sentence, _ in entries}) == count, 'The pressure corpus must be unique.')
    batches = [entries[index:index + batch_size] for index in range(0, len(entries), batch_size)]

    def translate(batch):
        inputs = [sentence for sentence, _ in batch]
        response = request(port, inputs)
        rows = translations(response, len(batch))
        return response[2], [dict(source=sentence, marker=marker, translation=row['translatedText'])
                             for (sentence, marker), row in zip(batch, rows)]

    print(f'Submitting {count} sentences in {len(batches)} requests with {workers} clients.', flush=True)
    started = time.perf_counter()
    with ThreadPoolExecutor(max_workers=workers) as pool:
        latency = []
        results = []
        failures = []
        futures = [pool.submit(translate, batch) for batch in batches]
        for future in futures:
            try:
                elapsed, rows = future.result()
                latency.append(elapsed)
                results.extend(rows)
            except Exception as exc:
                failures.append(str(exc))
    duration = time.perf_counter() - started
    latency.sort()
    misses = [row for row in results if row['marker'] not in row['translation']]
    metrics = dict(sentences=len(results), workers=workers, requests=len(batches), elapsed=duration,
                   sentences_per_second=len(results) / duration, errors=failures, marker_misses=len(misses))
    for name, fraction in (('p50', .50), ('p95', .95), ('max', 1.0)):
        if latency:
            metrics[name] = latency[round((len(latency) - 1) * fraction)]
    print(json.dumps(metrics, ensure_ascii=False), flush=True)
    if report:
        report.write_text(json.dumps(dict(metrics=metrics, results=results), ensure_ascii=False, indent=2),
                          encoding='utf-8')
    require(not failures and len(results) == count, 'Some pressure requests failed.')
    require(len(misses) / count <= .02, f'Too many translations missed the expected noun: {misses[:8]}')


def assert_owner(port, owner_pid):
    state = control('status')
    require(state.get('processId') == owner_pid and state.get('port') == port,
            f'Control pipe belongs to a different instance: {state}')
    return state


def await_status(port, owner_pid, predicate, seconds):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        state = assert_owner(port, owner_pid)
        if predicate(state):
            return state
        time.sleep(0.05)
    raise AssertionError(f'Control state did not meet expectation: {state}')


def closed(port):
    deadline = time.monotonic() + 30
    address = f'127.0.0.1:{port}'
    while time.monotonic() < deadline:
        table = subprocess.check_output(['netstat', '-ano', '-p', 'tcp'],
                                        encoding='utf-8', errors='replace', timeout=10)
        listeners = [line.split() for line in table.splitlines() if line.strip().startswith('TCP')]
        if not any(len(row) >= 5 and row[1] == address and row[3] == 'LISTENING' for row in listeners):
            print(f'No listening socket at {address}.', flush=True)
            return
        time.sleep(0.2)
    raise AssertionError(f'Listener at {port} remained open after stopping.')


def disconnect(port, owner_pid):
    workload = dict(contents=[sentence for sentence, _ in corpus()][:40], mimeType='text/plain',
                    sourceLanguageCode='en', targetLanguageCode='zh-CN')
    body = json.dumps(workload).encode('utf-8')
    headers = (f'POST {PATH} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n'
               f'Content-Type: application/json\r\nContent-Length: {len(body)}\r\n\r\n').encode('ascii')
    state = assert_owner(port, owner_pid)
    require('queuedRequests' in state and 'activeRequests' in state, 'Disconnect check needs queue counters.')
    clients = []
    try:
        for _ in range(32):
            client = socket.create_connection(('127.0.0.1', port), timeout=5)
            clients.append(client)
            client.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack('HH', 1, 0))
            client.sendall(headers + body)
        state = await_status(port, owner_pid,
                             lambda item: item['queuedRequests'] + item['activeRequests'] == len(clients), 6)
        require(state['activeRequests'] == 16 and state['queuedRequests'] == 16,
                f'Expected 16 active requests and 16 waiting requests: {state}')
        print('Before client disconnection:', state, flush=True)
    finally:
        for client in clients:
            client.close()
    state = await_status(port, owner_pid, lambda item: item['queuedRequests'] == item['activeRequests'] == 0, 8)
    print('After client disconnection:', state, flush=True)
    translations(request(port, ['Hello!']), 1)


def lifecycle(port, owner_pid, mode, delay_seconds):
    initial = assert_owner(port, owner_pid)
    print('Initial service state:', initial, flush=True)
    external = mode.startswith('external-')
    mode = mode.removeprefix('external-')
    # Each request takes multiple generations to finish. More requests than inference slots keep a queue.
    contents_count = 100 if external and mode == 'force' else 40
    if mode == 'drain':
        contents_count = 20 if external else 6
    workload = [sentence for sentence, _ in corpus()][:contents_count]
    slots = 32 if mode == 'drain' else 48
    with ThreadPoolExecutor(max_workers=slots + 1) as pool:
        pending = [pool.submit(request, port, workload) for _ in range(slots)]
        if 'queuedRequests' in initial and 'activeRequests' in initial:
            state = await_status(port, owner_pid,
                                 lambda item: item['queuedRequests'] + item['activeRequests'] == slots, 6)
            require(state['activeRequests'] == 16 and state['queuedRequests'] == slots - 16,
                    f'Expected 16 active requests and {slots - 16} waiting requests: {state}')
            print('Observed active generation and a waiting queue:', state, flush=True)
        else:
            time.sleep(0.25)
            print('Queue counters unavailable. Client pressure exceeds the configured inference slots.', flush=True)
        if mode == 'deadline':
            responses = [future.result(timeout=delay_seconds + 10) for future in pending]
            for response in responses:
                error(response, DEADLINE)
                require(abs(response[2] - delay_seconds) < 2,
                        f'Expected end-to-end deadline near {delay_seconds}s, observed {response[2]:.3f}s.')
            print(f'{len(responses)} deadline responses at {min(r[2] for r in responses):.3f}–'
                  f'{max(r[2] for r in responses):.3f}s.', flush=True)
            translations(request(port, ['Hello!']), 1)
            return
        if external:
            print('Ready for a stop or exit action in the desktop interface.', flush=True)
            await_status(port, owner_pid, lambda item: item['state'] == 'stopping', 75)
        else:
            assert_owner(port, owner_pid)
            print('Stop response:', control('stop'), flush=True)
        error(request(port, ['I arrived after the service stopped accepting requests.']), UNAVAILABLE)
        if mode == 'force':
            if external:
                print('New request was rejected. Ready for the force action in the desktop interface.', flush=True)
            else:
                assert_owner(port, owner_pid)
                print('Force-stop response:', control('forceStop'), flush=True)
        statuses = Counter()
        for future in pending:
            response = future.result()
            if mode == 'force' and response[0] != 200:
                error(response, CANCELLED)
            else:
                translations(response, len(workload))
            statuses[response[0]] += 1
        require(mode != 'force' or statuses[499] > 16,
                f'Expected more cancellations than active slots, received {statuses}.')
        print(f'Response counts after {mode} stop: {dict(statuses)}.', flush=True)
    closed(port)


def gpu_memory(label):
    args = ['nvidia-smi', '--query-gpu=index,name,memory.total,memory.used', '--format=csv,noheader,nounits']
    gpus = subprocess.check_output(args, text=True, timeout=10).strip().splitlines()
    compute = subprocess.check_output(['nvidia-smi', '--query-compute-apps=pid,process_name,used_memory',
                                       '--format=csv,noheader,nounits'],
                                      encoding='utf-8', errors='replace', timeout=10).splitlines()
    model_processes = [line for line in compute if 'llama-server.exe' in line.lower()]
    print(f'{label} GPU memory: {gpus}; llama-server: {model_processes or "none listed"}', flush=True)
    return int(gpus[0].split(',')[-1])


def check_backend_exit(pid):
    require(isinstance(pid, int) and pid > 0, 'Control status did not identify the inference process.')
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    kernel.OpenProcess.restype = wintypes.HANDLE
    kernel.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
    kernel.WaitForSingleObject.restype = wintypes.DWORD
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    handle = kernel.OpenProcess(0x00100000, False, pid)  # SYNCHRONIZE
    if handle:
        try:
            require(kernel.WaitForSingleObject(handle, 10_000) == 0, f'Inference PID {pid} still running.')
        finally:
            kernel.CloseHandle(handle)
    else:
        require(ctypes.get_last_error() == 87, f'Unable to verify inference PID {pid}.')
    print(f'Inference PID {pid} exited.', flush=True)


@contextmanager
def start_service(exe, port, evidence, tag):
    args = [str(exe), '--port', str(port)]
    with (evidence / f'{tag}.service.log').open('w', encoding='utf-8') as log:
        process = subprocess.Popen(args, cwd=exe.parent, stdout=log, stderr=subprocess.STDOUT)
        try:
            yield process
        finally:
            if process.poll() is None:
                process.kill()
                process.wait(timeout=15)


def wait_ready(port, service):
    deadline = time.monotonic() + 330
    saw_starting_rejection = False
    while time.monotonic() < deadline:
        require(service.poll() is None, f'Service exited during startup with {service.returncode}.')
        try:
            state = assert_owner(port, service.pid)
        except (OSError, ValueError):
            time.sleep(.1)
            continue
        require(state['state'] != 'failed', f'Service failed to start: {state}')
        if state['state'] == 'running':
            print('Ready:', state, '| observed startup 503:', saw_starting_rejection, flush=True)
            return state
        if state['state'] == 'starting' and not saw_starting_rejection:
            try:
                response = request(port, ['Please wait while the model loads.'])
            except OSError:
                pass
            else:
                if response[0] != 200:
                    error(response, UNAVAILABLE)
                    saw_starting_rejection = True
        time.sleep(.1)
    raise AssertionError('Service did not become ready before the startup deadline.')


def suite(exe, port, evidence, mode, report):
    exe = exe.resolve(strict=True)
    evidence = evidence.resolve()
    evidence.mkdir(parents=True, exist_ok=True)
    baseline = gpu_memory('Before startup')
    run_pressure = mode in ('launch-pressure', 'suite')
    run_lifecycle = mode in ('launch-lifecycle', 'suite')
    if run_pressure:
        with socket.socket() as occupied:
            occupied.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            occupied.bind(('127.0.0.1', port))
            occupied.listen()
            with start_service(exe, port, evidence, 'occupied-port') as probe:
                require(probe.wait(timeout=15) != 0, 'Service accepted an occupied port.')
                print('Occupied port rejected, exit code:', probe.returncode, flush=True)
    with start_service(exe, port, evidence, 'initial') as running:
        state = wait_ready(port, running)
        loaded = gpu_memory('Model loaded')
        require(loaded - baseline > 6000, 'Expected model GPU residency after startup.')
        smoke(port)
        if run_pressure:
            with start_service(exe, port, evidence, 'duplicate') as duplicate:
                require(duplicate.wait(timeout=15) != 0, 'Duplicate service acquired the single-instance lock.')
                require(assert_owner(port, running.pid) == state, 'Duplicate changed first instance state.')
                print('Duplicate launch rejected, exit code:', duplicate.returncode, flush=True)
            pressure(port, 16, 3000, 3, report or evidence / 'pressure.json')
        if run_lifecycle:
            disconnect(port, running.pid)
            lifecycle(port, running.pid, 'drain', 0)
        else:
            assert_owner(port, running.pid)
            print('Stop response:', control('stop'), flush=True)
            closed(port)
        require(running.wait(timeout=20) == 0, f'Service stop exit code: {running.returncode}')
        check_backend_exit(state.get('backendProcessId'))
    released = gpu_memory('After graceful stop')
    require(loaded - released > 6000, 'GPU model memory remained allocated after graceful stop.')
    if not run_lifecycle:
        return
    with start_service(exe, port, evidence, 'force') as running:
        state = wait_ready(port, running)
        lifecycle(port, running.pid, 'force', 0)
        require(running.wait(timeout=20) == 0, f'Service force-stop exit code: {running.returncode}')
        check_backend_exit(state.get('backendProcessId'))
    released = gpu_memory('After force stop')
    require(loaded - released > 6000, 'GPU model memory remained allocated after force stop.')
    config = exe.parent / 'translator.settings.json'
    with config.open('x', encoding='utf-8') as file:
        json.dump({'requestTimeoutSeconds': 2}, file)
    try:
        with start_service(exe, port, evidence, 'deadline') as running:
            state = wait_ready(port, running)
            lifecycle(port, running.pid, 'deadline', 2)
            running.kill()
            running.wait(timeout=15)
            closed(port)
            check_backend_exit(state.get('backendProcessId'))
    finally:
        config.unlink()
    released = gpu_memory('After killing the scheduler')
    require(loaded - released > 6000, 'GPU model memory remained allocated after scheduler crash.')
    with start_service(exe, port, evidence, 'recovered') as running:
        state = wait_ready(port, running)
        translations(request(port, ['Hello!']), 1)
        assert_owner(port, running.pid)
        print('Stop response:', control('stop'), flush=True)
        closed(port)
        require(running.wait(timeout=20) == 0, f'Restarted service stop exit code: {running.returncode}')
        check_backend_exit(state.get('backendProcessId'))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('mode', choices=('smoke', 'pressure', 'drain', 'force', 'external-drain', 'external-force',
                                         'deadline', 'disconnect', 'status', 'launch-smoke', 'launch-pressure',
                                         'launch-lifecycle', 'suite'))
    parser.add_argument('--port', type=int, default=18765)
    parser.add_argument('--owner-pid', type=int, help='Service process started by the tester.')
    parser.add_argument('--count', type=int, default=3000)
    parser.add_argument('--workers', type=int, default=16)
    parser.add_argument('--batch-size', type=int, default=3)
    parser.add_argument('--report', type=Path)
    parser.add_argument('--deadline-seconds', type=float, default=2)
    parser.add_argument('--service-exe', type=Path, help='Path to a test-only portable Translator.Service.exe.')
    parser.add_argument('--evidence', type=Path, help='Directory for test logs and the pressure output.')
    args = parser.parse_args()
    if args.mode == 'status':
        print(control('status'), flush=True)
    elif args.mode == 'smoke':
        smoke(args.port)
    elif args.mode == 'pressure':
        pressure(args.port, args.workers, args.count, args.batch_size, args.report)
    elif args.mode in ('launch-smoke', 'launch-pressure', 'launch-lifecycle', 'suite'):
        if not args.service_exe or not args.evidence:
            parser.error('--service-exe and --evidence are required for an automated release check')
        suite(args.service_exe, args.port, args.evidence, args.mode, args.report)
    elif args.mode == 'disconnect':
        if not args.owner_pid:
            parser.error('--owner-pid is required for disconnect checks')
        disconnect(args.port, args.owner_pid)
    else:
        if not args.owner_pid:
            parser.error('--owner-pid is required for lifecycle checks')
        lifecycle(args.port, args.owner_pid, args.mode, args.deadline_seconds)


if __name__ == '__main__':
    main()
