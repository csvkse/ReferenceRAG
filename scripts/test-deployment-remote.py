"""Exercise the Linux deployment scripts with fake Docker and HTTP commands."""

import hashlib
import io
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile
import unittest


SCRIPTS = Path(__file__).resolve().parent
SHELL = os.environ.get("REFERENCERAG_TEST_SH") or shutil.which("sh")
IMAGE = "registry.example.com/referencerag@sha256:" + "a" * 64


def shell_path(path):
    if os.name == "nt" and SHELL:
        return subprocess.check_output([SHELL, "-c", 'cygpath -au "$1"', "sh", path.as_posix()],
                                       text=True).strip()
    return path.as_posix()


class DeploymentTests(unittest.TestCase):
    def setUp(self):
        fixture = tempfile.TemporaryDirectory()
        self.addCleanup(fixture.cleanup)
        self.root = Path(fixture.name)
        bindir = self.root / "bin"
        bindir.mkdir()
        self.log = self.root / "calls"
        self.log.touch()
        self.target = self.root / "wwwroot"
        self.target.mkdir()
        self.state = self.root
        self.env = dict(os.environ, PATH=f"{bindir}{os.pathsep}{os.environ['PATH']}",
                        FIXTURE_BIN=shell_path(bindir), FIXTURE_LOG=shell_path(self.log), FIXTURE_ROOT=shell_path(self.root),
                        FIXTURE_TARGET=shell_path(self.target), MSYS2_ARG_CONV_EXCL="*")
        self.tool(bindir, "flock", 'test "${BUSY:-0}" = 0\n')
        self.tool(bindir, "sleep", "exit 0\n")
        self.tool(bindir, "date", '''
counter="$FIXTURE_ROOT/clock"
now=$(cat "$counter" 2>/dev/null) || now=0
printf '%s\\n' "$((now + 10))" > "$counter"
printf '%s\\n' "$now"
''')
        self.tool(bindir, "timeout", 'shift; exec "$@"\n')
        self.tool(bindir, "curl", '''
while [ "$#" -gt 1 ]; do
    if [ "$1" = -o ]; then out=$2; shift; fi
    shift
done
url=$1
case "$url" in
    */api/system/health) printf '%s' "${HTTP_HEALTH:-200}" ;;
    */index.html|*/app.js)
        if [ "${HTTP_STALE:-0}" = 1 ]; then printf 'stale' > "$out"; else cat "$FIXTURE_TARGET/${url##*/}" > "$out"; fi ;;
    *) exit 1 ;;
esac
''')
        self.tool(bindir, "docker", '''
printf '%s\\n' "$*" >> "$FIXTURE_LOG"
case "$1 $2" in
    'pull '*) test "${PULL_FAIL:-0}" = 0 ;;
    'image inspect') printf '%s\\n' "${IMAGE_VARIANT:-cpu}" ;;
    'ps -a') printf 'live old-id\\n' ;;
    'create '*) test "${CREATE_FAIL:-0}" = 0 && printf 'candidate-id\\n' ;;
    'rename old-id') printf '/%s\\n' "$3" > "$FIXTURE_ROOT/old-name" ;;
    'rename '*) exit 0 ;;
    'stop '*) exit 0 ;;
    'start candidate-id') test "${START_FAIL:-0}" = 0 ;;
    'start old-id') test "${RESTORE_FAIL:-0}" = 0 ;;
    'rm '*) exit 0 ;;
    'inspect '*)
        case "$*" in
            *Mounts*) printf '%s\\n' "${OTHER_MOUNT:-$FIXTURE_TARGET}" ;;
            *.Name*) cat "$FIXTURE_ROOT/old-name" ;;
            *.Id*previous*|*.Id*candidate*) exit 1 ;;
            *.Id*) printf 'old-id\\n' ;;
            *candidate-id*) printf 'running %s\\n' "${CANDIDATE_HEALTH:-healthy}" ;;
            *Health*) printf 'running healthy\\n' ;;
            *) printf 'true\\n' ;;
        esac ;;
    'exec '*) test "${PATCH_FAIL:-0}" = 0 && tar -xzf - -C "$FIXTURE_TARGET" ;;
    *) printf 'Unexpected Docker command: %s\\n' "$*" >&2; exit 99 ;;
esac
''')

    @staticmethod
    def tool(bindir, name, body):
        path = bindir / name
        path.write_bytes(("#!/bin/sh\n" + body).encode())
        path.chmod(0o700)

    def run_remote(self, script, args, *, archive=None, **env):
        self.assertTrue(SHELL, "Set REFERENCERAG_TEST_SH to a POSIX shell")
        shell_args = [shell_path(arg) if isinstance(arg, Path) else str(arg) for arg in args]
        bootstrap = 'export PATH="$FIXTURE_BIN:$PATH"; script=$1; shift; . "$script"'
        return subprocess.run([SHELL, "-c", bootstrap, "sh", (SCRIPTS / script).as_posix(), *shell_args],
                              input=archive, capture_output=True, timeout=15,
                              env=dict(self.env, **env))

    def official(self, image=IMAGE, **env):
        return self.run_remote("deploy-official.sh", ["live", 5123, "cpu", image,
                                                       self.state / "lock", "test"], **env)

    def hot(self, mode, assets, **env):
        stream = io.BytesIO()
        with tarfile.open(fileobj=stream, mode="w:gz") as bundle:
            for path, text in assets.items():
                data = text.encode()
                member = tarfile.TarInfo(path)
                member.size = len(data)
                bundle.addfile(member, io.BytesIO(data))
        return self.run_remote("deploy-frontend.sh", [mode, "live", 5124, self.target, self.state],
                               archive=stream.getvalue(), **env)

    def calls(self):
        return self.log.read_text().splitlines()

    def test_official_pulls_digest_and_only_removes_previous_after_health(self):
        result = self.official()
        self.assertEqual(result.returncode, 0, result.stderr)
        calls = self.calls()
        self.assertEqual(calls[0], f"pull {IMAGE}")
        self.assertLess(calls.index("start candidate-id"), calls.index("rm old-id"))
        self.assertIn("rename old-id live.previous-test", calls)

    def test_official_explicit_local_image_id_uses_local_image(self):
        image = "sha256:" + "b" * 64
        result = self.official(image=image, CANDIDATE_HEALTH="starting")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertTrue(self.calls()[0].endswith(image))
        self.assertFalse(any(line.startswith("pull ") for line in self.calls()))

    def test_official_restores_original_container_after_bad_health(self):
        result = self.official(CANDIDATE_HEALTH="unhealthy")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b"Previous container restored and healthy", result.stderr)
        self.assertIn("rm -f candidate-id", self.calls())
        self.assertIn("rename old-id live", self.calls())
        self.assertIn("start old-id", self.calls())

    def test_official_restores_original_container_when_start_fails(self):
        result = self.official(START_FAIL="1")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("start old-id", self.calls())

    def test_official_deadline_rejects_http_redirect_and_restores(self):
        result = self.official(CANDIDATE_HEALTH="starting", HTTP_HEALTH="302")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b"Production container did not reach healthy status", result.stderr)
        self.assertIn(b"Previous container restored and healthy", result.stderr)

    def test_official_create_failure_preserves_live_name_and_state(self):
        result = self.official(CREATE_FAIL="1")
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse(any(line.startswith(("rename ", "stop ", "rm ")) for line in self.calls()))

    def test_official_reports_when_original_container_cannot_restart(self):
        result = self.official(START_FAIL="1", RESTORE_FAIL="1")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b"restored as live but did not become healthy", result.stderr)
        self.assertNotIn("rm old-id", self.calls())

    def test_official_rejects_mismatch_before_changing_live_container(self):
        result = self.official(IMAGE_VARIANT="cuda")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b"hardware variant", result.stderr)
        self.assertFalse(any(call.startswith(("rename ", "stop ", "create ")) for call in self.calls()))

    def test_official_lock_contention_does_not_contact_docker(self):
        result = self.official(BUSY="1")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.calls(), [])

    def test_official_failed_pull_does_not_touch_existing_container(self):
        result = self.official(PULL_FAIL="1")
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.calls(), [f"pull {IMAGE}"])

    def test_dev_reconciles_managed_files_and_verifies_http(self):
        (self.target / "unmanaged.txt").write_text("outside manifest")
        first = self.hot("Dev", {"index.html": "one", "app.js": "one", "obsolete.js": "old"})
        self.assertEqual(first.returncode, 0, first.stderr)
        second = self.hot("Dev", {"index.html": "two", "app.js": "two"})
        self.assertEqual(second.returncode, 0, second.stderr)
        self.assertFalse((self.target / "obsolete.js").exists())
        self.assertTrue((self.target / "unmanaged.txt").exists())
        self.assertEqual(hashlib.sha256((self.target / "index.html").read_bytes()).hexdigest(),
                         hashlib.sha256(b"two").hexdigest())
        self.assertFalse(any(line.startswith("exec ") for line in self.calls()))

    def test_official_hot_patch_failure_is_reported_without_host_sync(self):
        result = self.hot("Official", {"index.html": "new", "app.js": "new"}, PATCH_FAIL="1")
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse((self.target / "index.html").exists())
        self.assertTrue(any(line.startswith("exec -i old-id ") for line in self.calls()))

    def test_dev_rejects_wrong_bind_mount(self):
        result = self.hot("Dev", {"index.html": "new", "app.js": "new"}, OTHER_MOUNT=self.env["FIXTURE_ROOT"])
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b"does not bind the expected frontend directory", result.stderr)
        self.assertFalse((self.target / "index.html").exists())

    def test_dev_mismatched_http_content_does_not_publish_manifest(self):
        (self.target / "index.html").write_text("last good deployment")
        result = self.hot("Dev", {"index.html": "new", "app.js": "new"}, HTTP_STALE="1")
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(b"Served frontend file does not match", result.stderr)
        self.assertIn(b"Previous Dev assets restored", result.stderr)
        self.assertFalse((self.state / ".frontend-live.manifest").exists())
        self.assertEqual((self.target / "index.html").read_text(), "last good deployment")
        self.assertFalse((self.target / "app.js").exists())


if __name__ == "__main__":
    unittest.main()
