"""Run the compiled Release API over loopback and verify its public boundaries."""
import json
import os
from pathlib import Path
import secrets
import subprocess
import time
from urllib.error import HTTPError, URLError
from urllib.request import urlopen

project = Path(__file__).resolve().parent / "api"
env = dict(os.environ, TABLE="startup-fixture", Jwt__Key=secrets.token_hex(32),
           ASPNETCORE_URLS="http://127.0.0.1:5198")
process = subprocess.Popen(["dotnet", "bin/Release/net8.0/PhraseX.Staging.Api.dll"], cwd=project, env=env)
base = env["ASPNETCORE_URLS"]
try:
    for _ in range(60):
        if process.poll() is not None:
            raise RuntimeError("API exited during startup")
        try:
            with urlopen(base + "/health", timeout=1) as response:
                assert json.load(response)["status"] == "ok"
            break
        except URLError:
            time.sleep(.25)
    else:
        raise RuntimeError("API failed to start")
    with urlopen(base + "/api/logos", timeout=5) as response:
        assert "phrasex.png" in json.load(response)
    with urlopen(base + "/logos/phrasex.png", timeout=5) as response:
        assert response.read(8) == bytes.fromhex("89504e470d0a1a0a")
    for route in ("profile", "collections", "admin/users", "admin/instagramaccounts"):
        try:
            urlopen(base + "/api/" + route, timeout=5)
        except HTTPError as error:
            assert error.code == 401
        else:
            raise AssertionError("Anonymous access to " + route)
finally:
    process.terminate()
    process.wait(timeout=15)
