"""Run Friday's demo with synthetic prompts, a private local planner and disposable databases."""
import argparse
import os
import secrets
import socket
import subprocess
import sys
import time
from contextlib import contextmanager
from pathlib import Path
from urllib.request import Request, urlopen

ROOT = Path(__file__).resolve().parents[1]
AI = ROOT / "src" / "ai-service"
PYTHON = AI / ".venv" / ("Scripts/python.exe" if os.name == "nt" else "bin/python")


@contextmanager
def database():
    # CI can supply a dedicated admin connection. Otherwise use an ephemeral local PostgreSQL container.
    specified = os.getenv("ORCHESTRA_TEST_ADMIN_CONNECTION")
    if specified:
        yield specified
        return
    password = secrets.token_hex(24)
    container = subprocess.check_output(
        ["docker", "run", "--rm", "-d", "-p", "127.0.0.1::5432", "-e", "POSTGRES_PASSWORD", "postgres:17-alpine"],
        env=os.environ | {"POSTGRES_PASSWORD": password}, text=True).strip()
    try:
        for _ in range(90):
            if subprocess.run(["docker", "exec", container, "pg_isready", "-h", "127.0.0.1", "-U", "postgres"],
                              stdout=subprocess.DEVNULL).returncode == 0:
                break
            time.sleep(1)
        else:
            raise SystemExit("The temporary PostgreSQL server did not start.")
        port = subprocess.check_output(["docker", "port", container, "5432/tcp"], text=True).strip().split(":")[-1]
        yield f"Host=127.0.0.1;Port={int(port)};Username=postgres;Password={password};Database=postgres"
    finally:
        subprocess.run(["docker", "stop", container], check=True, stdout=subprocess.DEVNULL)


@contextmanager
def private_service(gateway="", *, live=False, shared_token=None):
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]
    base = f"http://127.0.0.1:{port}/"
    token = shared_token or secrets.token_hex(32)
    env = os.environ | {"ORCHESTRA_AI_SERVICE_TOKEN": token, "ORCHESTRA_API_BASE_URL": gateway,
                        "ORCHESTRA_AGENT_TEST_FIXTURE": "0" if live else "1", "LANGSMITH_TRACING": "false",
                        "LANGCHAIN_TRACING_V2": "false"}
    process = subprocess.Popen([str(PYTHON), "-m", "uvicorn", "main:app" if live else "agent_fixture:app", "--app-dir", str(ROOT / "scripts"), "--host", "127.0.0.1",
                                "--port", str(port), "--log-level", "warning"], cwd=AI, env=env)
    try:
        for _ in range(200):
            if process.poll() is not None:
                raise SystemExit("FastAPI exited during startup.")
            try:
                with urlopen(Request(base + "health/live", headers={"Authorization": "Bearer " + token}), timeout=1):
                    break
            except OSError:
                time.sleep(0.15)
        else:
            raise SystemExit("FastAPI did not become live.")
        yield base, token
    finally:
        process.terminate()
        process.wait(timeout=10)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--python-only", action="store_true", help="Skip .NET and PostgreSQL.")
    parser.add_argument("--full", action="store_true", help="Include every .NET regression test.")
    args = parser.parse_args()
    subprocess.run(["uv", "sync", "--locked"], cwd=AI, check=True)
    subprocess.run([str(PYTHON), "week1_demo.py"], cwd=AI, check=True)
    subprocess.run([str(PYTHON), "week1_demo.py", "--health"], cwd=AI, check=True)
    subprocess.run([str(PYTHON), "agent_demo.py"], cwd=AI, check=True)
    subprocess.run([str(PYTHON), "-m", "unittest", "discover", "-v"], cwd=AI, check=True)
    if args.python_only:
        return
    with database() as connection, private_service() as (url, token):
        env = os.environ | {"ORCHESTRA_TEST_ADMIN_CONNECTION": connection, "ORCHESTRA_RUN_POSTGRES_TESTS": "true",
                            "ORCHESTRA_WEEK1_URL": url, "ORCHESTRA_AI_SERVICE_TOKEN": token}
        command = ["dotnet", "test", "tests/Orchestra.Api.Tests", "-m:1", "-p:UseSharedCompilation=false",
                   "--logger", "console;verbosity=detailed"]
        if not args.full:
            command += ["--filter", "FullyQualifiedName~WeekOneTests|FullyQualifiedName~Conversation_bills"]
        subprocess.run(command, cwd=ROOT, env=env, check=True)


if __name__ == "__main__":
    try:
        main()
    except FileNotFoundError as error:
        sys.exit(f"Missing {error.filename}. See docs/week1.md for setup.")
