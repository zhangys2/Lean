"""Fix-round-2 child fixtures. Each launcher picks one behavior; files are published atomically."""
import hashlib
import json
import os
import signal
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from fixture_result import write_result  # noqa: E402

STUBBORN_CHILD = (
    "import os, signal, sys, time\n"
    "signal.signal(signal.SIGTERM, signal.SIG_IGN)\n"
    "if sys.argv[2] == 'escape':\n"
    "    os.setsid()\n"
    "path = sys.argv[1]\n"
    "with open(path + '.tmp', 'w') as stream:\n"
    "    stream.write(str(os.getpid()))\n"
    "os.replace(path + '.tmp', path)\n"
    "while True:\n"
    "    time.sleep(1)\n"
)


def publish(path, text):
    with open(path + ".tmp", "w", encoding="utf-8") as stream:
        stream.write(text)
    os.replace(path + ".tmp", path)


def load_config():
    args = sys.argv[1:]
    if "--config" not in args:
        sys.exit(2)
    with open(args[args.index("--config") + 1], encoding="utf-8") as stream:
        return json.load(stream)


def wait_for(path):
    while not os.path.exists(path):
        time.sleep(0.01)


def stubborn(config):
    """Ignores SIGTERM; two TERM-ignoring grandchildren hold the pipes, one outside the group."""
    results = config["results-destination-folder"]
    signal.signal(signal.SIGTERM, signal.SIG_IGN)
    for name, mode in (("grandchild.pid", "stay"), ("escaped.pid", "escape")):
        subprocess.Popen([sys.executable, "-c", STUBBORN_CHILD, os.path.join(results, name), mode])
    wait_for(os.path.join(results, "grandchild.pid"))
    wait_for(os.path.join(results, "escaped.pid"))
    publish(os.path.join(results, "launcher.pid"), str(os.getpid()))
    publish(os.path.join(results, "ready"), "ready")
    wait_for(os.path.join(results, "release"))
    if os.path.exists(os.path.join(results, "parent-first")):
        write_result(config)
        return 0
    while True:
        time.sleep(1)


def env(config):
    results = config["results-destination-folder"]
    publish(os.path.join(results, "env.json"), json.dumps({
        "TMPDIR": os.environ.get("TMPDIR", ""),
        "STUDIO_RUN_ID": os.environ.get("STUDIO_RUN_ID", ""),
        "keys": sorted(os.environ.keys()),
    }))
    write_result(config)
    return 0


def launched_hash(config):
    results = config["results-destination-folder"]
    location = config["algorithm-location"]
    with open(location, "rb") as stream:
        digest = hashlib.sha256(stream.read()).hexdigest()
    publish(os.path.join(results, "launched.json"), json.dumps({"location": location, "sha256": digest}))
    write_result(config)
    return 0


def empty_summary(config):
    results = config["results-destination-folder"]
    with open(os.path.join(results, "summary.json"), "w", encoding="utf-8") as stream:
        stream.write("{}")
    return 0


def chatty(config):
    for index in range(2000):
        print("fixture progress line %d" % index)
    sys.stdout.flush()
    write_result(config)
    return 0


def traded(config):
    results = config["results-destination-folder"]
    write_result(config)
    with open(os.path.join(results, "fixture-order-events.json"), "w", encoding="utf-8") as stream:
        json.dump([{"symbolValue": "SPY", "status": "filled"}], stream)
    return 0


def gate(config):
    """Waits for a release file; the browser smoke uses it to hold a run in `running`."""
    results = config["results-destination-folder"]
    publish(os.path.join(results, "ready"), "ready")
    wait_for(os.path.join(results, "release"))
    write_result(config)
    return 0


ZOMBIE_PARENT = (
    "import os, sys, time\n"
    "child = os.fork()\n"
    "if child == 0:\n"
    "    os._exit(0)\n"
    "time.sleep(0.2)\n"
    "os.setsid()\n"
    "path = sys.argv[1]\n"
    "with open(path + '.tmp', 'w') as stream:\n"
    "    stream.write(str(os.getpid()))\n"
    "os.replace(path + '.tmp', path)\n"
    "while True:\n"
    "    time.sleep(1)\n"
)


def zombie(config):
    """Leaves a zombie in the run's process group whose (unmarked, moved-away) parent never reaps it."""
    results = config["results-destination-folder"]
    environment = dict(os.environ)
    environment.pop("STUDIO_RUN_ID", None)
    subprocess.Popen([sys.executable, "-c", ZOMBIE_PARENT, os.path.join(results, "zombie-parent.pid")],
                     env=environment, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                     stderr=subprocess.DEVNULL)
    wait_for(os.path.join(results, "zombie-parent.pid"))
    publish(os.path.join(results, "launcher.pid"), str(os.getpid()))
    write_result(config)
    return 0


BEHAVIORS = {
    "zombie": zombie,
    "stubborn": stubborn, "env": env, "hash": launched_hash, "empty-summary": empty_summary,
    "chatty": chatty, "traded": traded, "gate": gate,
}


def main(behavior):
    return BEHAVIORS[behavior](load_config())
