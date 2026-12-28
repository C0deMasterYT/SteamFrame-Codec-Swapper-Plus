"""Fixed-action temporary VRLink bind mount on the stock 7.2 decoder.

No module unload/load, driver unbind, firmware changes, installed-file writes,
or arbitrary shell commands. Read-only capture-format telemetry for 10-bit trials.
"""
import ctypes
import hashlib
import json
import os
import pathlib
import re
import select
import shutil
import signal
import stat
import struct
import subprocess
import sys
import tempfile
import time

RELEASE = '7.2.0-g72c2485b7cd2'
MODULE = pathlib.Path('/lib/modules') / RELEASE / 'kernel/drivers/media/platform/qcom/iris/qcom-iris.ko'
MODULE_SHA = 'cfebf91d498c1732353492cf0188e1ff4841cc702b954a8ec846604aa25fa0f8'
FIRMWARE = pathlib.Path('/lib/firmware/qcom/vpu/vpu33_4v.mbn')
FIRMWARE_SHA = '7b829fc1c8ce7cca836d10e898b99c5bcbd86e22073b690147168c9d0a5de378'
CLIENT = pathlib.Path('/opt/steamvr/tools/vrlink/bin/linuxarm64/vrlink')
CLIENT_STOCK_SHA = '8ccabd2192c6988cd939be8e9adaefd7fa96b240cfe4fa7e0809fda6ec4cc92f'
CLIENT_TRIAL_SHA = '3ed23485e6e187866e3f84eaaa3b0dfbd171f99d23396c7768b2a87c8e8f537a'
DECODER = pathlib.Path('/dev/video-dec0')
LOCK = pathlib.Path('/run/steam-frame-av1-stock72.lock')
PATCHES = ((0x35BD4, 0x5288A903, 0x528AC823), (0x35BE0, 0x72A86AC3, 0x72A62603))


def digest(data):
    return hashlib.sha256(data).hexdigest()


def read_digest(path):
    return digest(path.read_bytes())


def make_client(original):
    if digest(original) != CLIENT_STOCK_SHA:
        raise RuntimeError('Stock VRLink fingerprint changed')
    if original[:6] != b'\x7fELF\x02\x01' or struct.unpack_from('<H', original, 18)[0] != 183:
        raise RuntimeError('Expected little-endian AArch64 ELF64')
    phoff = struct.unpack_from('<Q', original, 32)[0]
    entry, count = struct.unpack_from('<HH', original, 54)
    if entry != 56 or phoff + entry * count > len(original):
        raise RuntimeError('Invalid ELF program headers')
    segments = []
    for index in range(count):
        kind, flags, offset, va, _, size = struct.unpack_from('<IIQQQQ', original, phoff + index * entry)
        if kind == 1 and flags & 1:
            if offset + size > len(original):
                raise RuntimeError('Invalid executable load range')
            segments.append((offset, va, size))
    modified = bytearray(original)
    for va, before, after in PATCHES:
        offsets = [offset + va - start for offset, start, size in segments if start <= va and va + 4 <= start + size]
        if len(offsets) != 1 or struct.unpack_from('<I', original, offsets[0])[0] != before:
            raise RuntimeError('Unexpected VRLink instruction layout')
        struct.pack_into('<I', modified, offsets[0], after)
    if digest(modified) != CLIENT_TRIAL_SHA:
        raise RuntimeError('Unexpected AV1 candidate fingerprint')
    return bytes(modified)


def decoder_info():
    info = DECODER.stat()
    if not stat.S_ISCHR(info.st_mode):
        raise RuntimeError('Decoder alias is not a character device')
    node = pathlib.Path('/sys/dev/char') / f'{os.major(info.st_rdev)}:{os.minor(info.st_rdev)}'
    device = node / 'device'
    driver = device / 'driver'
    if driver.resolve().name != 'qcom-iris' or (driver / 'module').resolve() != pathlib.Path('/sys/module/qcom_iris'):
        raise RuntimeError('Expected stock qcom_iris decoder binding')
    if (node / 'name').read_text().strip() != 'qcom-iris-decoder':
        raise RuntimeError('Expected Qualcomm Iris video decoder')
    return info.st_rdev, device.resolve().name


def stock_guard():
    if os.uname().release != RELEASE:
        raise RuntimeError('Unsupported kernel; no changes made')
    if len(MODULE_SHA) != 64 or any(ch not in '0123456789abcdef' for ch in MODULE_SHA):
        raise RuntimeError('Tested module fingerprint has not been pinned; no changes made')
    if not pathlib.Path('/sys/module/qcom_iris').is_dir() or pathlib.Path('/sys/module/steam_frame_av1_lab').exists():
        raise RuntimeError('Expected stock Iris module only')
    if read_digest(MODULE) != MODULE_SHA or read_digest(FIRMWARE) != FIRMWARE_SHA:
        raise RuntimeError('Stock module or firmware fingerprint changed; no changes made')
    return decoder_info()


def file_identity(path):
    st = path.stat()
    return st.st_dev, st.st_ino


def client_mount_count():
    # mountinfo reports the canonical target, with octal escapes for whitespace.
    target = str(CLIENT.resolve(strict=True)).replace('\\', '\\134').replace(' ', '\\040').replace('\t', '\\011').replace('\n', '\\012')
    return sum(line.split()[4] == target for line in pathlib.Path('/proc/self/mountinfo').read_text().splitlines())


def command(args, timeout=15):
    result = subprocess.run(args, capture_output=True, text=True, timeout=timeout)
    if result.returncode:
        raise RuntimeError(f'{args[0]} failed: {result.stderr[:300]}')
    return result.stdout


def decoder_user_kind(process, comm, stock_identity, trial_identity):
    # Identify actual VRLink executables by inode, not the mutable comm
    # name. Only the expected Steam UI executable is a permitted background
    # context; unidentifiable or other users remain activation blockers.
    try:
        identity = file_identity(process / 'exe')
        if trial_identity is not None and identity == trial_identity:
            return 'trial-vrlink'
        if identity == stock_identity:
            return 'stock-vrlink'
        executable = os.readlink(process / 'exe')
        if comm == 'steamwebhelper' and executable.startswith('/') and pathlib.PurePosixPath(executable).name == 'steamwebhelper':
            return 'steamwebhelper'
    except OSError:
        pass
    return 'unknown'


def blocking_decoder_users(users):
    return [user for user in users if user.get('decoder_user') != 'steamwebhelper']


def require_shared_decoder():
    # Device Caps, not the aggregate driver capabilities. V4L2 mem2mem
    # properties are local to each open file handle; still require this
    # exact decoder to advertise multiplanar M2M and streaming.
    info = command(['v4l2-ctl', '-d', str(DECODER), '--info'])
    caps = re.search(r'^\s*Device Caps\s*:\s*0x([0-9a-fA-F]+)\s*$', info, re.MULTILINE)
    if caps is None or int(caps.group(1), 16) & 0x04004000 != 0x04004000:
        raise RuntimeError('Stock decoder has not confirmed shared multiplanar memory-to-memory streaming')


def query_video_format(fd, buffer_type):
    import fcntl
    # AArch64 struct v4l2_format is 208 bytes; multiplanar union starts at 8.
    data = bytearray(208)
    struct.pack_into('<I', data, 0, buffer_type)
    fcntl.ioctl(fd, 0xc0d05604, data, True) # VIDIOC_G_FMT, read only
    width, height, raw = struct.unpack_from('<II4s', data, 8)
    return {'fourcc': raw.decode('ascii', errors='replace'), 'width': width, 'height': height}


class Session:
    def __init__(self):
        self.directory = None
        self.source = None
        self.attempted = False
        self.prepared = False
        self.decoder = None
        self.stock_identity = None

    def own_mount(self):
        return (self.source is not None and self.source.exists() and client_mount_count() == 1
                and file_identity(self.source) == file_identity(CLIENT))

    def stock_client(self):
        if client_mount_count() != 0 or read_digest(CLIENT) != CLIENT_STOCK_SHA:
            raise RuntimeError('Unexpected VRLink mount or fingerprint; refusing to alter it')

    def decoder_users(self, rdev):
        stock_identity = self.stock_identity or file_identity(CLIENT)
        trial_identity = file_identity(self.source) if self.source is not None and self.source.exists() else None
        result = []
        for process in pathlib.Path('/proc').glob('[0-9]*'):
            try:
                comm = (process / 'comm').read_text().strip()
                for fd in (process / 'fd').iterdir():
                    try:
                        st = fd.stat()
                        if stat.S_ISCHR(st.st_mode) and st.st_rdev == rdev:
                            kind = decoder_user_kind(process, comm, stock_identity, trial_identity)
                            result.append({'pid': int(process.name), 'comm': comm, 'device': str(DECODER),
                                           'decoder_user': kind, 'patched_client': kind == 'trial-vrlink'})
                            break
                    except (OSError, ProcessLookupError):
                        continue
            except (OSError, ProcessLookupError):
                continue
        return result

    def inventory(self):
        rdev, platform = stock_guard()
        sha = read_digest(CLIENT)
        active = self.own_mount()
        if active:
            if sha != CLIENT_TRIAL_SHA:
                raise RuntimeError('Mounted client fingerprint changed')
        else:
            self.stock_client()
        users = self.decoder_users(rdev)
        return {'release': RELEASE, 'stock_sha256': MODULE_SHA, 'firmware_sha256': FIRMWARE_SHA,
                'current_driver': 'qcom-iris', 'stock_loaded': True, 'trial_loaded': False,
                'client_trial_active': active, 'client_codec': 'AV1' if active else 'HEVC',
                'client_sha256': sha, 'decoder_nodes': [str(DECODER)], 'platform_device': platform,
                'open_decoder_users': users, 'blocking_decoder_users': blocking_decoder_users(users),
                'stock_driver_path': True}

    def prepare(self):
        if self.prepared:
            raise RuntimeError('Already prepared')
        self.decoder, _ = stock_guard()
        self.stock_client()
        self.stock_identity = file_identity(CLIENT)
        original = CLIENT.read_bytes()
        candidate = make_client(original)
        self.directory = pathlib.Path(tempfile.mkdtemp(prefix='steam-frame-stock72-', dir='/run'))
        self.source = self.directory / 'vrlink'
        with self.source.open('xb') as output:
            output.write(candidate)
        # Root owns the directory; clients need traversal and executable access,
        # but other users cannot replace the candidate.
        self.source.chmod(0o755)
        self.directory.chmod(0o755)
        self.prepared = True
        return {'prepared': True, 'persistent_changes': False, 'module_changes': False}

    def load_av1(self):
        if not self.prepared:
            raise RuntimeError('Prepare rollback first')
        rdev, _ = stock_guard()
        self.stock_client()
        if rdev != self.decoder:
            raise RuntimeError(f'Decoder device identity changed (prepared {self.decoder}, current {rdev}); stop and inspect')
        users = self.decoder_users(rdev)
        blockers = blocking_decoder_users(users)
        if blockers:
            raise RuntimeError('Decoder is in use by VRLink or an unknown process; stop stream first: ' + json.dumps(blockers)[:600])
        if users:
            require_shared_decoder()
        # Query only. The stock module is never reloaded or reconfigured,
        # and the Steam UI's independent decoder context is left untouched.
        formats = command(['v4l2-ctl', '-d', str(DECODER), '--list-formats-out'])
        if "'AV01'" not in formats:
            raise RuntimeError('Stock decoder no longer advertises AV1')
        return {'bound': True, 'stock_driver_path': True, 'persistent_changes': False}

    def capture_capabilities(self):
        stock_guard()
        formats = command(['v4l2-ctl', '-d', str(DECODER), '--list-formats'])
        return {'capture_formats': re.findall(r"'([A-Z0-9]{4})'", formats)}

    def capture_format(self):
        # Query only the verified patched VRLink's decoder context, not a new
        # V4L2 file handle (which would have unrelated default formats).
        rdev, _ = stock_guard()
        if not self.own_mount() or read_digest(CLIENT) != CLIENT_TRIAL_SHA:
            raise RuntimeError('Expected the owned AV1 client mount')
        if os.uname().machine != 'aarch64':
            return {'contexts': [], 'query_error': 'Unsupported architecture'}
        libc = ctypes.CDLL(None, use_errno=True)
        libc.syscall.restype = ctypes.c_long
        contexts = []
        errors = set()
        for process in self.patched_processes():
            try:
                pidfd = os.pidfd_open(int(process.name))
                try:
                    if file_identity(process / 'exe') != file_identity(self.source):
                        continue
                    for fd in (process / 'fd').iterdir():
                        try:
                            info = fd.stat()
                            if not stat.S_ISCHR(info.st_mode) or info.st_rdev != rdev:
                                continue
                            # Linux AArch64 pidfd_getfd syscall 438.
                            duplicate = libc.syscall(ctypes.c_long(438), ctypes.c_int(pidfd), ctypes.c_int(int(fd.name)), ctypes.c_uint(0))
                            if duplicate < 0:
                                errors.add('pidfd_getfd errno ' + str(ctypes.get_errno()))
                                continue
                            try:
                                info = os.fstat(duplicate)
                                if not stat.S_ISCHR(info.st_mode) or info.st_rdev != rdev:
                                    continue
                                contexts.append({'pid': int(process.name), 'capture': query_video_format(duplicate, 9), 'output': query_video_format(duplicate, 10)})
                            finally:
                                os.close(duplicate)
                        except OSError as error:
                            errors.add('decoder query errno ' + str(error.errno))
                finally:
                    os.close(pidfd)
            except OSError as error:
                errors.add('process query errno ' + str(error.errno))
        return {'contexts': contexts, 'query_error': ', '.join(sorted(errors)) or None}

    def client_av1(self):
        self.load_av1()
        if self.source is None or read_digest(self.source) != CLIENT_TRIAL_SHA:
            raise RuntimeError('Staged client fingerprint changed')
        self.attempted = True
        try:
            command(['mount', '--bind', str(self.source), str(CLIENT)])
            if not self.own_mount() or read_digest(CLIENT) != CLIENT_TRIAL_SHA:
                raise RuntimeError('Temporary client bind could not be verified')
        except BaseException:
            self.client_stock()
            raise
        return {'mounted': True, 'codec': 'AV1', 'sha256': CLIENT_TRIAL_SHA, 'persistent_changes': False}

    def patched_processes(self):
        if self.source is None or not self.source.exists():
            return []
        identity = file_identity(self.source)
        result = []
        for process in pathlib.Path('/proc').glob('[0-9]*'):
            try:
                if file_identity(process / 'exe') == identity:
                    result.append(process)
            except (OSError, ProcessLookupError):
                pass
        return result

    def stop_patched_processes(self):
        # Stop only processes whose executable is the exact mounted candidate.
        # pidfd prevents signalling a recycled PID. Normal CEF stop should leave none.
        for process in self.patched_processes():
            try:
                fd = os.pidfd_open(int(process.name))
                try:
                    if file_identity(process / 'exe') == file_identity(self.source):
                        signal.pidfd_send_signal(fd, signal.SIGTERM)
                finally:
                    os.close(fd)
            except (OSError, ProcessLookupError):
                pass
        end = time.monotonic() + 5
        while self.patched_processes() and time.monotonic() < end:
            time.sleep(.1)
        if self.patched_processes():
            raise RuntimeError('Patched VRLink still running; close it before restoration')

    def client_stock(self):
        if self.own_mount():
            # CEF can keep a transient reference to the executable after
            # the exact trial process exits. Retry only EBUSY-like failures
            # on the same owned mount, never force or lazily detach it.
            deadline = time.monotonic() + 10
            while True:
                self.stop_patched_processes()
                if not self.own_mount():
                    raise RuntimeError('Client mount unexpectedly changed')
                try:
                    command(['umount', str(CLIENT)])
                    break
                except RuntimeError as error:
                    if 'target is busy' not in str(error).lower() or time.monotonic() >= deadline:
                        raise
                    time.sleep(.25)
        self.stock_client()
        self.attempted = False
        return {'restored': True, 'sha256': CLIENT_STOCK_SHA}

    def rollback(self):
        self.client_stock()
        return {'operations': [], 'inventory': self.inventory()}

    def cleanup(self):
        if self.attempted:
            self.client_stock()
        if self.directory:
            if self.own_mount():
                raise RuntimeError('Temporary mount remains; reboot the Frame before retrying')
            shutil.rmtree(self.directory)
            self.directory = self.source = None

    def close(self):
        # An explicit protocol acknowledgement is emitted only after
        # temporary files are gone and the installed client is verified.
        self.cleanup()
        self.stock_client()
        return {'closed': True, 'stock_client_verified': True, 'sha256': CLIENT_STOCK_SHA}



class RequestReader:
    """Bounded LF-delimited input, bypassing TextIO read-ahead after sudo."""
    def __init__(self, fd):
        self.fd = fd
        self.buffer = bytearray()

    def read(self, timeout):
        """Return one nonblank line, b'' on timeout, or None on EOF."""
        deadline = time.monotonic() + timeout
        while True:
            newline = self.buffer.find(b'\n')
            if newline >= 0:
                if newline + 1 > 4096:
                    raise RuntimeError('Oversized request')
                line = bytes(self.buffer[:newline + 1])
                del self.buffer[:newline + 1]
                # sudo's password reader stops at CR or LF. Ignore a leftover
                # newline or other whitespace instead of emitting a JSON error.
                if line.strip():
                    return line
                continue
            if len(self.buffer) >= 4096:
                raise RuntimeError('Oversized request')
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                return b''
            ready, _, _ = select.select([self.fd], [], [], remaining)
            if not ready:
                return b''
            block = os.read(self.fd, 4096)
            if not block:
                if self.buffer:
                    raise RuntimeError('Unterminated request at EOF')
                return None
            self.buffer.extend(block)

def main():
    import fcntl
    if os.geteuid() != 0:
        raise RuntimeError('Administrator authentication did not succeed')
    # One owner on the Frame even if two different Windows PCs try to start it.
    fd = os.open(LOCK, os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    try:
        info = os.fstat(fd)
        if not stat.S_ISREG(info.st_mode) or info.st_uid != 0:
            raise RuntimeError('Invalid stock trial lock')
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        session = Session()
        actions = {'inventory': session.inventory, 'prepare': session.prepare,
                   'load-av1': session.load_av1, 'client-av1': session.client_av1,
                   'client-stock': session.client_stock, 'rollback': session.rollback,
                   'capture-capabilities': session.capture_capabilities, 'capture-format': session.capture_format}
        def terminate(signum, frame):
            raise SystemExit(128 + signum)
        signal.signal(signal.SIGTERM, terminate)
        signal.signal(signal.SIGHUP, terminate)
        print(json.dumps({'root_ready': True, 'stock_driver_path': True}), flush=True)
        try:
            deadline = time.monotonic() + 7200
            reader = RequestReader(sys.stdin.fileno())
            while time.monotonic() < deadline:
                line = reader.read(min(10, max(0, deadline - time.monotonic())))
                if line is None:
                    break
                if not line:
                    continue
                closing = False
                try:
                    request = json.loads(line.decode('utf-8'))
                    if not isinstance(request, dict) or set(request) != {'action'} or not isinstance(request['action'], str):
                        raise ValueError('Invalid action request')
                    action = request['action']
                    if action == 'close':
                        closing = True
                        response = {'ok': True, 'result': session.close()}
                    else:
                        if action not in actions:
                            raise ValueError('Unknown stock trial action')
                        response = {'ok': True, 'result': actions[action]()}
                except (json.JSONDecodeError, UnicodeDecodeError):
                    response = {'ok': False, 'error': 'Invalid nonblank JSON request'}
                except Exception as error:
                    response = {'ok': False, 'error': type(error).__name__ + ': ' + str(error)}
                print(json.dumps(response), flush=True)
                if closing:
                    if not response['ok']:
                        raise SystemExit(1)
                    break
        finally:
            session.cleanup()
    finally:
        os.close(fd)


def check_stock_read_only():
    """A failed SSH handshake can be checked without sudo or a codec session."""
    try:
        stock_guard()
        Session().stock_client()
    except (OSError, RuntimeError, ValueError):
        return 'stock-unverified'
    return 'stock-verified'


if __name__ == '__main__':
    # The tray sends this file over stdin to python3 - for a read-only check.
    # The administrator session always runs via python3 -c.
    if sys.argv == ['-']:
        print(check_stock_read_only())
    else:
        main()




