"""Run the complete local acceptance suite or two explicitly authorized live samples."""
import argparse
import os
import socket
import subprocess
import sys
from contextlib import ExitStack, contextmanager
from pathlib import Path

from week1 import AI, PYTHON, ROOT, database, private_service


@contextmanager
def workers(connection, live_models=None, evidence=None):
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        gateway = f"http://127.0.0.1:{probe.getsockname()[1]}"
    live = live_models is not None
    with ExitStack() as stack:
        url, token = stack.enter_context(private_service(gateway, live=live))
        env = {key: value for key, value in os.environ.items() if "API_KEY" not in key}
        env.update(ORCHESTRA_WEEK2_URL=url, ORCHESTRA_WEEK2_GATEWAY=gateway, ORCHESTRA_AI_SERVICE_TOKEN=token,
                   ORCHESTRA_WEEK2_LIVE="true" if live else "false", ORCHESTRA_RUN_POSTGRES_TESTS="true",
                   ORCHESTRA_TEST_ADMIN_CONNECTION=connection)
        if live:
            env.pop("ORCHESTRA_WEEK1_URL", None)
            env.update(live_models)
            env["ORCHESTRA_WEEK2_EVIDENCE"] = str(evidence)
        else:
            env["ORCHESTRA_WEEK1_URL"], _ = stack.enter_context(private_service(shared_token=token))
        yield env


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--live", action="store_true",
                        help="Send one bounded generation per approved provider. May consume provider quota.")
    args = parser.parse_args()
    # Load dotenv and provider validation helpers in the project's locked interpreter.
    if Path(sys.prefix).resolve() != (AI / ".venv").resolve():
        subprocess.run(["uv", "sync", "--locked"], cwd=AI, check=True)
        os.execv(str(PYTHON), [str(PYTHON), str(Path(__file__).resolve()), *sys.argv[1:]])
    models = None
    evidence = None
    if args.live:
        sys.path.insert(0, str(AI))
        from live_check import approved_models
        models = approved_models()
        from datetime import UTC, datetime
        evidence = ROOT / "TestResults" / ("week2-live-" + datetime.now(UTC).strftime("%Y%m%dT%H%M%SZ") + ".jsonl")
        evidence.parent.mkdir(parents=True, exist_ok=True)
        print(f"Sanitized live evidence will be written to {evidence}", flush=True)
    else:
        subprocess.run([str(PYTHON), "-m", "unittest", "discover", "-v"], cwd=AI, check=True)
    with database() as connection, workers(connection, models, evidence) as env:
        command = ["dotnet", "test", "tests/Orchestra.Api.Tests", "-m:1", "-p:UseSharedCompilation=false",
                   "--logger", "console;verbosity=normal"]
        if args.live:
            command += ["--filter", "FullyQualifiedName~Week2_live_"]
        subprocess.run(command, cwd=ROOT, env=env, check=True)
        if args.live and (not evidence.exists() or len(evidence.read_text().splitlines()) != 2):
            raise SystemExit("Two distinct real provider records are required.")


if __name__ == "__main__":
    try:
        main()
    except FileNotFoundError as error:
        sys.exit(f"Missing {error.filename}. See docs/week2.md for prerequisites.")
    except subprocess.CalledProcessError as error:
        sys.exit(f"Week 2 check failed during {Path(error.cmd[0]).name}. Review the preceding test output.")
