const el = (id) => document.getElementById(id);
const form = (id) => el(id);
let session, selected, pending, busy = false;
const storageKey = () => "store-pending:" + session.subject;
function savePending() {
  if (pending) sessionStorage.setItem(storageKey(), JSON.stringify(pending));
  else sessionStorage.removeItem(storageKey());
}
function validateSelection() {
  const quantity = form("checkout").elements.quantity;
  quantity.max = String(Math.max(1, Math.min(99, selected?.stock ?? 1)));
  const enough = !!selected && Number(quantity.value) <= selected.stock;
  if (selected) {
    el("selection").textContent = enough ? selected.name :
      selected.stock ? selected.name + " has only " + selected.stock + " available. Reduce the quantity." :
        selected.name + " is sold out. Choose another item.";
  }
  el("submit").disabled = !enough || !session || !!pending || busy || !quantity.validity.valid;
}
const pause = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

async function api(path, { method = "GET", body, key } = {}) {
  const headers = {};
  if (session) headers.Authorization = "Bearer " + session.token;
  if (body) headers["Content-Type"] = "application/json";
  if (key) headers["Idempotency-Key"] = key;
  const response = await fetch(path, { method, headers, body: body && JSON.stringify(body),
    signal: AbortSignal.timeout(5000) });
  if (!response.ok) throw Object.assign(new Error("Request failed"), { status: response.status });
  return response.status === 204 ? null : response.json();
}

async function catalog() {
  el("catalog-status").textContent = "Loading stock…";
  try {
    const products = await api("/products");
    if (selected) {
      const fresh = products.find((product) => product.id === selected.id);
      selected = fresh ?? { ...selected, stock: 0 };
      validateSelection();
    }
    el("products").replaceChildren(...products.map((product) => {
      const card = document.createElement("article");
      const title = document.createElement("h3");
      const detail = document.createElement("p");
      const button = document.createElement("button");
      title.textContent = product.name;
      detail.textContent = "$" + (product.cents / 100).toFixed(2) + " · " + product.stock + " available";
      button.type = "button";
      button.textContent = product.stock ? "Choose " + product.name : "Sold out";
      button.disabled = !product.stock;
      button.onclick = () => {
        if (busy || pending) return;
        selected = product;
        validateSelection();
        if (session?.role === "Customer") form("checkout").elements.quantity.focus();
        else if (!session) form("login").elements.name.focus();
      };
      if (session?.role === "Admin") {
        button.disabled = false;
        button.textContent = "Edit " + product.name;
        button.onclick = () => {
          const fields = form("admin").elements;
          fields.id.value = product.id;
          fields.name.value = product.name;
          fields.cents.value = product.cents;
          fields.name.focus();
        };
      }
      card.append(title, detail, button);
      return card;
    }));
    el("catalog-status").textContent = products.length ? "" : "There are no products yet.";
  } catch {
    el("catalog-status").textContent = "Stock is temporarily unavailable. Try Refresh stock.";
  }
}

function showSession() {
  el("login").hidden = !!session;
  el("logout").hidden = !session;
  el("checkout").hidden = session?.role !== "Customer";
  el("admin").hidden = session?.role !== "Admin";
  validateSelection();
}

form("login").onsubmit = async (event) => {
  event.preventDefault();
  const button = form("login").querySelector("button");
  button.disabled = true;
  try {
    session = await api("/login", { method: "POST", body: Object.fromEntries(new FormData(event.target)) });
    event.target.reset();
    pending = session.role === "Customer" ? JSON.parse(sessionStorage.getItem(storageKey()) ?? "null") : undefined;
    showSession();
    el("logout").focus();
    if (session.role === "Admin") await catalog();
    else if (pending) {
      el("status").textContent = "Resuming your previous order…";
      void track();
    }
  } catch (error) {
    el("login-status").textContent = error.status === 401 ? "Check the demo username and password." : "Sign-in is temporarily unavailable.";
  } finally { button.disabled = false; }
};
el("logout").onclick = () => {
  session = selected = pending = undefined;
  for (const id of ["status", "notice", "wallet-status", "login-status", "admin-status"]) el(id).textContent = "";
  el("selection").textContent = "Choose an item above.";
  el("resume").hidden = true;
  showSession();
  form("login").elements.name.focus();
  void catalog();
};

const stateText = {
  Reserving: "Reserving stock…", Paying: "Waiting for mock payment…",
  Releasing: "Payment declined. Restoring stock…", Paid: "Mock order paid.",
  PaymentFailed: "Mock payment declined. Stock restored.", Rejected: "The requested stock could not be reserved."
};
const terminal = new Set(["Paid", "PaymentFailed", "Rejected"]);

async function track() {
  if (busy || !pending) return;
  const restoreFocus = document.activeElement === el("resume") || document.activeElement === el("submit");
  if (restoreFocus) el("status").focus();
  busy = true;
  el("logout").disabled = el("submit").disabled = true;
  el("resume").hidden = true;
  try {
    pending.id ??= (await api("/orders", { method: "POST", body: pending.body, key: pending.key })).id;
    savePending();
    for (let n = 0; n < 30; n++) {
      const order = await api("/orders/" + pending.id);
      el("status").textContent = stateText[order.state];
      if (terminal.has(order.state)) {
        pending = undefined;
        savePending();
        for (let retry = 0; retry < 5; retry++) {
          try {
            const notice = await api("/orders/" + order.id + "/notice");
            el("notice").textContent = "Notification received: " + stateText[notice.state];
            break;
          } catch { await pause(400); }
        }
        await catalog();
        return;
      }
      await pause(600);
    }
    el("status").textContent = "Order still processing. Check again below.";
  } catch (error) {
    el("status").textContent = error.status === 401 ? "Session expired. Sign in again." :
      "Connection interrupted. Check again to resume the same order.";
  } finally {
    busy = false;
    el("logout").disabled = false;
    el("resume").hidden = !pending;
    validateSelection();
    if (restoreFocus && document.activeElement === el("status") && pending) el("resume").focus();
  }
}

form("checkout").onsubmit = (event) => {
  event.preventDefault();
  if (!selected || pending || busy || el("submit").disabled) return;
  const fields = event.target.elements;
  pending = { key: crypto.randomUUID(), body: { product: selected.id,
    quantity: Number(fields.quantity.value), payment: fields.payment.value } };
  savePending();
  el("notice").textContent = "";
  el("status").textContent = "Submitting order…";
  void track();
};
el("resume").onclick = track;
el("wallet").onclick = async () => {
  try {
    const { approved, declined } = await api("/wallet");
    el("wallet-status").textContent = approved + " approved · " + declined + " declined";
  } catch { el("wallet-status").textContent = "Wallet temporarily unavailable."; }
};
form("admin").onsubmit = async (event) => {
  event.preventDefault();
  const button = event.target.querySelector("button");
  const { id, name, cents, addStock } = Object.fromEntries(new FormData(event.target));
  button.disabled = true;
  try {
    await api("/products/" + encodeURIComponent(id), { method: "PUT",
      body: { name, cents: Number(cents), addStock: Number(addStock) } });
    el("admin-status").textContent = "Product saved.";
    await catalog();
  } catch { el("admin-status").textContent = "Could not save the product. Check the fields and try again."; }
  finally { button.disabled = false; }
};
form("checkout").elements.quantity.oninput = validateSelection;
el("refresh").onclick = catalog;
void catalog();
