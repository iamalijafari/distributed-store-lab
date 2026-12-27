"""Run against a fresh disposable Compose project."""
from concurrent.futures import ThreadPoolExecutor
from urllib.request import Request, urlopen
from urllib.error import HTTPError, URLError
import json
import subprocess
import time
import uuid

BASE = "http://127.0.0.1:5080"


def api(path, body=None, token=None, key=None, method=None):
    headers = {}
    if token:
        headers["Authorization"] = "Bearer " + token
    if key:
        headers["Idempotency-Key"] = key
    data = None
    if body is not None:
        data = json.dumps(body).encode()
        headers["Content-Type"] = "application/json"
    try:
        with urlopen(Request(BASE + path, data, headers, method=method), timeout=5) as reply:
            raw = reply.read()
            return reply.status, json.loads(raw) if raw and reply.headers.get_content_type() == "application/json" else raw
    except HTTPError as error:
        return error.code, None


def wait(check, limit=60):
    deadline = time.monotonic() + limit
    while time.monotonic() < deadline:
        try:
            if result := check():
                return result
        except (URLError, TimeoutError, ConnectionResetError):
            pass
        time.sleep(.3)
    raise AssertionError("Timed out: " + check.__name__)


def compose(*args):
    subprocess.run(["docker", "compose", *args], check=True, timeout=80)


def login(name):
    status, result = api("/login", {"name": name, "password": name + "-demo"})
    return result["token"] if status == 200 else None


def stock(product):
    status, results = api("/products")
    if status == 200:
        return next(row["stock"] for row in results if row["id"] == product)


def checkout(customer):
    def submit(product, quantity, payment="approve", key=None):
        status, order = api("/orders", dict(product=product, quantity=quantity, payment=payment),
                            customer, key or str(uuid.uuid4()))
        assert status == 202, status
        return order["id"]
    return submit


def main():
    admin = wait(lambda: login("admin"))
    customer = wait(lambda: login("customer"))
    guest = wait(lambda: login("guest"))
    wait(lambda: stock("field") == 3)
    change = dict(name="Demo cards", cents=500, addStock=2)
    assert api("/orders", {}, key=str(uuid.uuid4()))[0] == 401
    assert api("/wallet")[0] == 401
    assert api("/orders", {}, token=admin, key=str(uuid.uuid4()))[0] == 403
    assert api("/products/cards", change, customer, method="PUT")[0] == 403
    assert api("/products/cards", change, admin, method="PUT")[0] == 204
    assert stock("cards") == 2
    submit = checkout(customer)
    assert api("/orders", dict(product="field", quantity=0, payment="approve"),
               customer, str(uuid.uuid4()))[0] == 400

    def final(order_id):
        def terminal():
            status, order = api("/orders/" + order_id, token=customer)
            if status == 200 and order["state"] in ("Paid", "PaymentFailed", "Rejected"):
                return order
        return wait(terminal)

    key = str(uuid.uuid4())
    compose("stop", "broker")
    try:
        order_id = submit("pencil", 2, key=key)
        assert submit("pencil", 2, key=key) == order_id
        assert api("/orders", dict(product="pencil", quantity=1, payment="approve"), customer, key)[0] == 409
        assert api("/orders/" + order_id, token=customer)[1]["state"] == "Reserving"
        assert api("/orders/" + order_id, token=guest)[0] == 404
        assert stock("pencil") == 8
    finally:
        compose("up", "-d", "--no-deps", "--force-recreate", "broker")
    assert final(order_id)["state"] == "Paid" and stock("pencil") == 6
    wait(lambda: api("/orders/" + order_id + "/notice", token=customer) == (200, {"state": "Paid"}))
    assert api("/orders/" + order_id + "/notice", token=guest)[0] == 404
    assert api("/wallet", token=guest)[1] == {"approved": 0, "declined": 0}
    print("PASS identity roles, ownership, outage recovery, idempotency and notification")

    with ThreadPoolExecutor(2) as pool:
        ids = list(pool.map(lambda _: submit("field", 3), range(2)))
    outcomes = [final(id) for id in ids]
    assert sorted(order["state"] for order in outcomes) == ["Paid", "Rejected"]
    assert next(order for order in outcomes if order["state"] == "Rejected")["error"] == "insufficient_stock"
    assert stock("field") == 0
    assert final(submit("folio", 2, "decline"))["state"] == "PaymentFailed" and stock("folio") == 5
    assert final(submit("folio", 2, "ambiguous"))["state"] == "Paid" and stock("folio") == 3
    assert final(submit("missing", 1))["error"] == "unknown_product"
    assert api("/wallet", token=customer)[1] == {"approved": 3, "declined": 1}
    print("PASS concurrent stock, payment failure compensation and ambiguous reconciliation")

    compose("pause", "inventory")
    try:
        start = time.monotonic()
        assert api("/products")[0] == 503 and time.monotonic() - start < 3
        start = time.monotonic()
        assert api("/products")[0] == 503 and time.monotonic() - start < .8
        assert api("/orders/" + order_id, token=customer)[1]["state"] == "Paid"
    finally:
        compose("unpause", "inventory")
    wait(lambda: stock("field") == 0)
    print("PASS dependency timeout, circuit cooldown and recovery")


if __name__ == "__main__":
    main()
