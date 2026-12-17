"""Proves the rep budgets Budgets tab shows its chains while SAP's customer list is still loading.

Run against a stub API that holds GET api/rep-budgets/customers back (the scratchpad's rep_budgets_stub.py,
or any API whose SAP is slow). Opens the Budgets tab, times how long the store grid takes to appear, shoots it
with the "still loading" note, then waits for the customer pickers to fill and shoots again.

    VERIFY_WEB_URL=http://localhost:5071 python drive_rep_budgets_slow_sap.py <stub base url>
"""
import json
import os
import sys
import time
import urllib.request

sys.path.insert(0, os.path.dirname(__file__))
from cdp import Chrome  # noqa: E402
import verify  # noqa: E402

STUB = sys.argv[1].rstrip("/") if len(sys.argv) > 1 else None
OUT = os.path.join("artifacts", "verify", time.strftime("%Y%m%d-%H%M%S") + "-rep-budgets-slow-sap")
os.makedirs(OUT, exist_ok=True)


def stub_log():
    if not STUB:
        return []
    with urllib.request.urlopen(STUB + "/__requests", timeout=5) as response:
        return json.loads(response.read())


def present(c, selector):
    return bool(c.eval(f"!!document.querySelector({json.dumps(selector)})"))


result = {"checks": {}, "console_errors": []}
with Chrome() as c:
    verify._login(c)
    c.screenshot(os.path.join(OUT, "00-after-login.png"), full_page=False)
    c.goto(verify.WEB + "/reports/rep-budgets")
    c.install_error_trap()
    c.wait_for("#rbg-tab-budgets", timeout=30)

    started = time.time()
    c.click("#rbg-tab-budgets")
    c.wait_for("#rbg-grid", timeout=20)
    grid_after = round(time.time() - started, 1)
    result["checks"]["grid_seconds_after_click"] = grid_after
    result["checks"]["loading_note_while_waiting"] = present(c, "#rbg-customers-loading")
    result["checks"]["stores_listed"] = c.eval("[...document.querySelectorAll('#rbg-grid .rbg-label')].map(i => i.value)")
    result["checks"]["save_and_budgets_enabled"] = c.eval(
        "!document.querySelector('#rbg-grid input[type=number]').disabled && !document.querySelector('#rbg-add').disabled")
    c.screenshot(os.path.join(OUT, "01-budgets-while-sap-loads.png"))

    deadline = time.time() + 60
    while time.time() < deadline and present(c, "#rbg-customers-loading"):
        time.sleep(0.5)
    result["checks"]["names_seconds_after_click"] = round(time.time() - started, 1)
    result["checks"]["loading_note_gone"] = not present(c, "#rbg-customers-loading")
    result["checks"]["error_note"] = present(c, "#rbg-customers-error")
    result["checks"]["picker_text"] = c.text("#rbg-grid")[:600]
    c.screenshot(os.path.join(OUT, "02-budgets-after-sap-answers.png"))
    result["console_errors"] = c.console_errors()

result["stub_requests"] = [r for r in stub_log() if "rep-budgets" in r["path"]]
checks = result["checks"]
result["ok"] = bool(
    checks["grid_seconds_after_click"] < 5
    and checks["loading_note_while_waiting"]
    and checks["loading_note_gone"]
    and not checks["error_note"]
    and "KA-A AVONDALE" in checks["picker_text"].upper()
    and not result["console_errors"])
with open(os.path.join(OUT, "result.json"), "w", encoding="utf-8") as f:
    json.dump(result, f, indent=2)
print(json.dumps(result, indent=2))
print("evidence:", OUT)
sys.exit(0 if result["ok"] else 1)
