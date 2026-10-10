#!/usr/bin/env python3
"""Verify the actual Runner image's fixed init, signals, exits and orphan reaping."""
import json
import pathlib
import subprocess
import sys
import time
import uuid


def main():
    image, directory = sys.argv[1:]
    evidence = pathlib.Path(directory)
    evidence.mkdir(parents=True, exist_ok=True)
    names = []
    try:
        record_image(image, evidence)
        normal = create_container(image, names, evidence)
        docker(evidence, "start", normal)
        wait_for_health(normal, evidence)
        verify_topology(normal, evidence)
        verify_orphan_reaping(normal, evidence)
        verify_shutdown(normal, evidence)
        verify_exit_propagation(image, names, evidence)
        verify_missing_init(image, names, evidence)
        print("PASS actual Runner image: tini PID1, .NET child, signals/exits, orphan reap and missing-init failure")
    finally:
        remove_containers(names, evidence)


def record_image(image, evidence):
    template = ('{"id":{{json .Id}},"platform":"{{.Os}}/{{.Architecture}}",'
                '"revision":{{json (index .Config.Labels "org.opencontainers.image.revision")}},'
                '"entrypoint":{{json .Config.Entrypoint}},"digests":{{json .RepoDigests}}}')
    identity = json.loads(docker(evidence, "image", "inspect", "--format", template, image).stdout)
    assert identity["entrypoint"] == ["/usr/bin/tini", "--", "dotnet", "ForgeMission.Runner.dll"], "Unexpected image entrypoint"
    revision = identity["revision"]
    assert len(revision) == 40 and all(c in "0123456789abcdef" for c in revision), "Missing source revision"
    identity["image"] = image
    (evidence / "image-identity.json").write_text(json.dumps(identity, indent=2))
    print(json.dumps(identity))


def create_container(image, names, evidence, *options):
    name = "forge-hosting-" + uuid.uuid4().hex
    names.append(name)
    docker(evidence, "create", "--name", name, *options, image)
    return name


def wait_for_health(name, evidence):
    deadline = time.monotonic() + 30
    code = "import urllib.request; print(urllib.request.urlopen('http://127.0.0.1:8080/health', timeout=1).read().decode())"
    while time.monotonic() < deadline:
        result = docker(evidence, "exec", name, "python3", "-c", code, check=False, timeout=5)
        if result.returncode == 0:
            assert json.loads(result.stdout)["status"] == "ok", "Unexpected health result"
            return
        time.sleep(0.2)
    raise TimeoutError("Normal Runner image did not become ready within 30 seconds")


def verify_topology(name, evidence):
    code = """import json,pathlib
p=pathlib.Path('/proc')
children=(p/'1/task/1/children').read_text().split()
assert (p/'1/comm').read_text().strip()=='tini', 'Init is not PID1'
assert len(children)==1, 'Expected one direct init child'
child=p/children[0]
assert (child/'comm').read_text().strip()=='dotnet', 'Init child is not dotnet'
command=(child/'cmdline').read_bytes().split(b'\\0')
assert command[:2]==[b'dotnet',b'ForgeMission.Runner.dll'], 'Unexpected .NET command'
print(json.dumps({'init_pid':1,'child_pid':int(children[0]),'command':[x.decode() for x in command if x]}))
"""
    topology = docker(evidence, "exec", name, "python3", "-c", code).stdout
    (evidence / "process-topology.json").write_text(topology)
    docker(evidence, "exec", name, "/usr/bin/tini", "--version")
    docker(evidence, "exec", name, "dpkg-query", "-W", "tini")


def verify_orphan_reaping(name, evidence):
    prefix = "/tmp/forge-orphan-" + uuid.uuid4().hex
    pid = int(docker(evidence, "exec", name, "python3", "-c", ORPHAN, prefix).stdout.strip())
    deadline = time.monotonic() + 5
    read_ready = "import pathlib,sys; print(pathlib.Path(sys.argv[1]+'.ready').read_text())"
    while time.monotonic() < deadline:
        ready = docker(evidence, "exec", name, "python3", "-c", read_ready, prefix, check=False, timeout=5)
        if ready.returncode == 0:
            value = json.loads(ready.stdout)
            assert value == {"pid": pid, "parent": 1}, "Orphan was not adopted by init"
            break
        time.sleep(0.05)
    else:
        raise TimeoutError("Orphan did not report init adoption within 5 seconds")
    docker(evidence, "exec", name, "python3", "-c", "import os,signal,sys; os.kill(int(sys.argv[1]),signal.SIGTERM)", str(pid))
    wait_for_reap(name, pid, evidence)
    time.sleep(2.2)
    docker(evidence, "exec", name, "python3", "-c",
           "import pathlib,sys; assert not pathlib.Path(sys.argv[1]+'.sentinel').exists(), 'Orphan continued executing'", prefix)
    print(f"PASS orphan {pid}: adopted by PID1, terminated, reaped, delayed sentinel absent")


def wait_for_reap(name, pid, evidence):
    deadline = time.monotonic() + 5
    code = "import pathlib,sys; print(pathlib.Path('/proc/'+sys.argv[1]).exists())"
    while time.monotonic() < deadline:
        if docker(evidence, "exec", name, "python3", "-c", code, str(pid), timeout=5).stdout.strip() == "False":
            return
        time.sleep(0.05)
    raise TimeoutError(f"Orphan process entry {pid} was not reaped within 5 seconds")


def verify_shutdown(name, evidence):
    docker(evidence, "kill", "--signal=TERM", name)
    assert docker(evidence, "wait", name, timeout=10).stdout.strip() == "0", "Normal .NET exit was not propagated"
    logs = docker(evidence, "logs", name)
    assert "Application is shutting down" in logs.stdout + logs.stderr, "SIGTERM did not reach normal .NET host"
    print("PASS normal SIGTERM forwarding and graceful .NET exit0")


def verify_exit_propagation(image, names, evidence):
    name = "forge-hosting-" + uuid.uuid4().hex
    names.append(name)
    docker(evidence, "create", "--name", name, "--entrypoint", "/usr/bin/tini", image,
           "--", "python3", "-c", "raise SystemExit(37)")
    docker(evidence, "start", name)
    assert docker(evidence, "wait", name, timeout=10).stdout.strip() == "37", "Direct child exit37 was not propagated"
    print("PASS controlled init direct-child exit37 propagation")


def verify_missing_init(image, names, evidence):
    name = create_container(image, names, evidence, "--tmpfs", "/usr/bin:ro")
    failed = docker(evidence, "start", name, check=False)
    assert failed.returncode != 0 and "/usr/bin/tini" in failed.stdout + failed.stderr, "Missing init did not fail visibly"
    state = json.loads(docker(evidence, "inspect", "--format", "{{json .State}}", name).stdout)
    assert not state["Running"] and state["Pid"] == 0, "Missing init launched a fallback process"
    print("PASS fixed entrypoint fails startup when init is missing; no .NET fallback")


def remove_containers(names, evidence):
    failures = []
    for name in names:
        docker(evidence, "logs", name, check=False)
        result = docker(evidence, "rm", "--force", name, check=False)
        if result.returncode != 0:
            failures.append(name + ": " + result.stderr)
    if failures:
        raise RuntimeError("Owned container cleanup failed: " + "; ".join(failures))


def docker(evidence, *arguments, check=True, timeout=30):
    try:
        result = subprocess.run(["docker", *arguments], capture_output=True, text=True, timeout=timeout)
    except subprocess.TimeoutExpired as failure:
        with (evidence / "docker-commands.log").open("a") as log:
            log.write(json.dumps({"arguments": arguments, "timeout": timeout, "error": str(failure)}) + "\n")
        raise
    with (evidence / "docker-commands.log").open("a") as log:
        log.write(json.dumps({"arguments": arguments, "exit": result.returncode,
                              "stdout": result.stdout, "stderr": result.stderr}) + "\n")
    if check and result.returncode != 0:
        raise RuntimeError(f"Docker {arguments[0]} failed ({result.returncode}): {result.stderr}")
    return result


ORPHAN = """import json,os,pathlib,sys,time
pid=os.fork()
if pid:
    print(pid,flush=True)
    os._exit(0)
null=os.open('/dev/null',os.O_RDWR)
for fd in (0,1,2): os.dup2(null,fd)
os.close(null)
deadline=time.monotonic()+5
while os.getppid()!=1 and time.monotonic()<deadline: time.sleep(.01)
pathlib.Path(sys.argv[1]+'.ready').write_text(json.dumps({'pid':os.getpid(),'parent':os.getppid()}))
time.sleep(2)
pathlib.Path(sys.argv[1]+'.sentinel').write_text('continued')
time.sleep(30)
"""


if __name__ == "__main__":
    main()
