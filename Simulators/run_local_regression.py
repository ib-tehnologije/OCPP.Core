from __future__ import annotations

import os
import signal
import subprocess
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path


REPO_ROOT = Path(__file__).resolve().parent.parent
OUTPUT_ROOT = REPO_ROOT / "Simulators" / "output" / f"regression-{time.strftime('%Y-%m-%dT%H-%M-%S')}"
DB_PATH = OUTPUT_ROOT / "OCPP.Core.e2e.sqlite"
SINK_DIR = OUTPUT_ROOT / "emails"
SCENARIO_SUMMARY_PATH = OUTPUT_ROOT / "scenario-summary.json"

SERVER_HTTP_BASE = os.environ.get("SERVER_HTTP_BASE", "http://127.0.0.1:19081")
MGMT_HTTP_BASE = os.environ.get("MGMT_HTTP_BASE", "http://127.0.0.1:19082")
SERVER_API_BASE = f"{SERVER_HTTP_BASE}/API"

SERVER_DLL = REPO_ROOT / "OCPP.Core.Server" / "bin" / "Debug" / "net8.0" / "OCPP.Core.Server.dll"
MANAGEMENT_DLL = REPO_ROOT / "OCPP.Core.Management" / "bin" / "Debug" / "net8.0" / "OCPP.Core.Management.dll"

SERVER_API_KEY = os.environ.get("SERVER_API_KEY", "36029A5F-B736-4DA9-AE46-D66847C9062C")
CP16_ID = os.environ.get("CP16_ID", "Test1234")
CP20_ID = os.environ.get("CP20_ID", "TestAAA")
CP21_ID = os.environ.get("CP21_ID", "TestBBB")

# Payment-provider switch; keep in sync with Simulators/lib/payment_provider_env.mjs.
PAYMENT_PROVIDER_ENV_VAR = "OCPP_E2E_PAYMENT_PROVIDER"
KNOWN_PAYMENT_PROVIDERS = {"stripe": "Stripe", "saferpay": "Saferpay"}


def resolve_payment_provider() -> str:
    raw = os.environ.get(PAYMENT_PROVIDER_ENV_VAR, "").strip()
    if not raw:
        return "Stripe"

    provider = KNOWN_PAYMENT_PROVIDERS.get(raw.lower())
    if provider is None:
        supported = ", ".join(KNOWN_PAYMENT_PROVIDERS.values())
        raise RuntimeError(f"Unsupported {PAYMENT_PROVIDER_ENV_VAR}='{raw}'. Supported values: {supported}.")

    return provider


def payment_provider_server_env(provider: str) -> dict[str, str]:
    """Extra server env for the selected provider.

    Both modes pin Payments:DefaultProvider and Payments:ReturnBaseUrl, so Payments:* or Saferpay:* values from
    the developer's environment cannot switch the run to another provider or return host.
    """
    if provider != "Saferpay":
        return {
            "Payments__DefaultProvider": "Stripe",
            "Payments__ReturnBaseUrl": MGMT_HTTP_BASE.rstrip("/"),
            "Saferpay__Enabled": "false",
        }

    # The Stripe mock settings stay configured so the Stripe gateway remains registered.
    return {
        "Payments__DefaultProvider": "Saferpay",
        "Payments__ReturnBaseUrl": MGMT_HTTP_BASE.rstrip("/"),
        "Saferpay__Enabled": "true",
        "Saferpay__UseMockServices": "true",
        "Saferpay__MockPayerEmail": "driver@example.test",
        "Saferpay__NotifyBaseUrl": SERVER_API_BASE.rstrip("/"),
    }


def payment_provider_management_env(provider: str) -> dict[str, str]:
    """Management reads Payments:DefaultProvider only for the Stripe webhook-secret banner; pinned in both modes."""
    return {"Payments__DefaultProvider": "Saferpay" if provider == "Saferpay" else "Stripe"}


def wait_for_http(url: str, label: str, timeout_seconds: int = 90) -> None:
    started_at = time.time()
    while time.time() - started_at < timeout_seconds:
        try:
            with urllib.request.urlopen(url, timeout=1):
                return
        except urllib.error.HTTPError as error:
            if 300 <= error.code < 500:
                return
        except Exception:
            pass

        time.sleep(1)

    raise RuntimeError(f"Timed out waiting for {label} at {url}")


def start_process(name: str, command: list[str], extra_env: dict[str, str]) -> subprocess.Popen:
    env = os.environ.copy()
    env.update(
        {
            "ASPNETCORE_ENVIRONMENT": "Development",
            "ConnectionStrings__SqlServer": "",
            "ConnectionStrings__SQLite": f"Filename={DB_PATH};foreign keys=True",
        }
    )
    env.update(extra_env)
    return subprocess.Popen(command, cwd=REPO_ROOT, env=env)


def run_command(name: str, command: list[str], extra_env: dict[str, str] | None = None) -> None:
    env = os.environ.copy()
    if extra_env:
      env.update(extra_env)

    completed = subprocess.run(command, cwd=REPO_ROOT, env=env, check=False)
    if completed.returncode != 0:
        raise RuntimeError(f"{name} failed with exit code {completed.returncode}")


def terminate_process(process: subprocess.Popen) -> None:
    if process.poll() is not None:
        return

    process.terminate()
    try:
        process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        process.kill()


def seed_test_stack() -> None:
    run_command(
        "seed-test-stack",
        [
            "node",
            "--input-type=module",
            "-e",
            (
                "import { seedTestStack } from './Simulators/lib/sqlite_helpers.mjs'; "
                "await seedTestStack(process.env.SQLITE_DB_PATH, { "
                "cp16Id: process.env.CP16_ID, "
                "cp20Id: process.env.CP20_ID, "
                "cp21Id: process.env.CP21_ID "
                "});"
            ),
        ],
        {
            "SQLITE_DB_PATH": str(DB_PATH),
            "CP16_ID": CP16_ID,
            "CP20_ID": CP20_ID,
            "CP21_ID": CP21_ID,
        },
    )


def main() -> int:
    payment_provider = resolve_payment_provider()
    print(f"Payment provider for new checkouts: {payment_provider}", flush=True)

    if not SERVER_DLL.exists() or not MANAGEMENT_DLL.exists():
        raise RuntimeError("Build the solution first so the server and management DLLs exist in bin/Debug/net8.0.")

    OUTPUT_ROOT.mkdir(parents=True, exist_ok=True)
    SINK_DIR.mkdir(parents=True, exist_ok=True)

    server = start_process(
        "server",
        ["dotnet", str(SERVER_DLL)],
        {
            "Kestrel__Endpoints__Http__Url": SERVER_HTTP_BASE,
            "ApiKey": SERVER_API_KEY,
            "Stripe__Enabled": "true",
            "Stripe__UseMockServices": "true",
            "Stripe__ApiKey": "test",
            "Stripe__ReturnBaseUrl": MGMT_HTTP_BASE,
            "Stripe__MockCustomerEmail": "driver@example.test",
            "Notifications__EnableCustomerEmails": "true",
            "Notifications__SinkDirectory": str(SINK_DIR),
            "Invoices__Enabled": "false",
            "Payments__IdleFeeExcludedTimeZoneId": "UTC",
            "Payments__RemoteStartRetry__Enabled": "true",
            "Payments__RemoteStartRetry__MinIntervalSeconds": "0",
            "Hangfire__EnableDashboard": "false",
            **payment_provider_server_env(payment_provider),
        },
    )

    management = start_process(
        "management",
        ["dotnet", str(MANAGEMENT_DLL)],
        {
            "Kestrel__Endpoints__Http__Url": MGMT_HTTP_BASE,
            "ServerApiUrl": SERVER_API_BASE,
            "ApiKey": SERVER_API_KEY,
            "Hangfire__EnableDashboard": "false",
            **payment_provider_management_env(payment_provider),
        },
    )

    try:
        wait_for_http(f"{SERVER_HTTP_BASE}/", "server")
        seed_test_stack()
        wait_for_http(f"{MGMT_HTTP_BASE}/Public/Map", "management")

        run_command(
            "e2e-smoke",
            ["node", "Simulators/e2e_smoke_test.mjs"],
            {
                "SERVER_HTTP_BASE": SERVER_HTTP_BASE,
                "SERVER_API_BASE": SERVER_API_BASE,
                "SERVER_WS_BASE": SERVER_HTTP_BASE.replace("http", "ws", 1) + "/OCPP",
                "MGMT_HTTP_BASE": MGMT_HTTP_BASE,
                "SERVER_API_KEY": SERVER_API_KEY,
                "SQLITE_DB_PATH": str(DB_PATH),
                "OCPP_SCENARIO_OUTPUT": str(SCENARIO_SUMMARY_PATH),
                "CP16_ID": CP16_ID,
                "CP20_ID": CP20_ID,
                "CP21_ID": CP21_ID,
            },
        )

        for protocol in ("1.6", "2.0.1", "2.1"):
            for scenario in ("stop_then_unplug", "suspended_idle_then_unplug", "quiet_hours_idle_excluded", "live_meter_progress"):
                run_command(
                    f"scenario-{protocol}-{scenario}",
                    ["node", "Simulators/ocpp_scenario_runner.mjs", f"--protocol={protocol}", f"--scenario={scenario}"],
                    {
                        "SERVER_HTTP_BASE": SERVER_HTTP_BASE,
                        "SERVER_API_BASE": SERVER_API_BASE,
                        "SERVER_WS_BASE": SERVER_HTTP_BASE.replace("http", "ws", 1) + "/OCPP",
                        "MGMT_HTTP_BASE": MGMT_HTTP_BASE,
                        "SERVER_API_KEY": SERVER_API_KEY,
                        "SQLITE_DB_PATH": str(DB_PATH),
                        "CP16_ID": CP16_ID,
                        "CP20_ID": CP20_ID,
                        "CP21_ID": CP21_ID,
                    },
                )

        run_command(
            "playwright",
            ["npm", "--prefix", "Simulators/playwright", "test"],
            {
                "MGMT_HTTP_BASE": MGMT_HTTP_BASE,
                "SERVER_HTTP_BASE": SERVER_HTTP_BASE,
                "SERVER_API_BASE": SERVER_API_BASE,
                "SERVER_WS_BASE": SERVER_HTTP_BASE.replace("http", "ws", 1) + "/OCPP",
                "SERVER_API_KEY": SERVER_API_KEY,
                "SQLITE_DB_PATH": str(DB_PATH),
                "EMAIL_SINK_DIR": str(SINK_DIR),
                "CP16_ID": CP16_ID,
                "CP20_ID": CP20_ID,
                "CP21_ID": CP21_ID,
            },
        )
    finally:
        terminate_process(management)
        terminate_process(server)

    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except KeyboardInterrupt:
        raise SystemExit(130)
