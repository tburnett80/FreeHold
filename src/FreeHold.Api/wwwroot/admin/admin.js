// The admin page: signs in at the server's OpenID Connect provider (authorization code with PKCE) and calls the admin
// API. The server checks every call; nothing here decides what anyone may do. Text is only ever set as text.
"use strict";

const $ = id => document.getElementById(id);
const redirectUri = `${location.origin}/admin/`;
const store = sessionStorage; // Tokens go when the tab is closed.

let settings;
let provider;

function show(message) {
  $("message").textContent = message || "";
  $("message").hidden = !message;
}

function base64Url(bytes) {
  return btoa(String.fromCharCode(...bytes)).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

const random = () => base64Url(crypto.getRandomValues(new Uint8Array(32)));

async function discover() {
  settings = settings || await (await fetch("/api/v1/admin/sign-in")).json();
  if (!provider) {
    const address = `${settings.authority.replace(/\/$/, "")}/.well-known/openid-configuration`;
    provider = await (await fetch(address)).json();
  }
}

async function signIn() {
  await discover();
  const verifier = random();
  const state = random();
  store.setItem("verifier", verifier);
  store.setItem("state", state);
  const query = new URLSearchParams({
    response_type: "code",
    client_id: settings.clientId,
    redirect_uri: redirectUri,
    scope: "openid profile email",
    state,
    code_challenge: base64Url(sha256(new TextEncoder().encode(verifier))),
    code_challenge_method: "S256",
  });
  location.assign(`${provider.authorization_endpoint}?${query}`);
}

async function requestTokens(values) {
  await discover();
  const response = await fetch(provider.token_endpoint, {
    method: "POST",
    body: new URLSearchParams({ client_id: settings.clientId, ...values }),
  });
  if (!response.ok) return false;
  const tokens = await response.json();
  store.setItem("access", tokens.access_token);
  if (tokens.refresh_token) store.setItem("refresh", tokens.refresh_token);
  if (tokens.id_token) store.setItem("id", tokens.id_token);
  return true;
}

async function finishSignIn() {
  const query = new URLSearchParams(location.search);
  if (!query.has("code") && !query.has("error")) return;
  history.replaceState(null, "", redirectUri);
  const expected = store.getItem("state");
  const verifier = store.getItem("verifier");
  store.removeItem("state");
  store.removeItem("verifier");
  if (!query.has("code") || !expected || query.get("state") !== expected) {
    throw new Error("Sign-in did not finish. Try again.");
  }
  const signedIn = await requestTokens({
    grant_type: "authorization_code",
    code: query.get("code"),
    redirect_uri: redirectUri,
    code_verifier: verifier,
  });
  if (!signedIn) throw new Error("The sign-in provider did not give a token.");
}

async function signOut() {
  const idToken = store.getItem("id");
  store.clear();
  await discover();
  if (provider.end_session_endpoint && idToken) {
    const query = new URLSearchParams({ id_token_hint: idToken, post_logout_redirect_uri: redirectUri });
    location.assign(`${provider.end_session_endpoint}?${query}`);
  } else {
    location.reload();
  }
}

async function api(method, path, body) {
  const call = () => fetch(`/api/v1/admin/${path}`, {
    method,
    headers: {
      Authorization: `Bearer ${store.getItem("access")}`,
      ...(body ? { "Content-Type": "application/json" } : {}),
    },
    body: body ? JSON.stringify(body) : undefined,
  });
  let response = await call();
  const refresh = store.getItem("refresh");
  if (response.status === 401 && refresh
      && await requestTokens({ grant_type: "refresh_token", refresh_token: refresh })) {
    response = await call();
  }
  if (response.status === 401) {
    store.clear();
    showSignedOut();
    throw new Error("Your sign-in ran out. Sign in again.");
  }
  if (!response.ok) {
    const problem = await response.json().catch(() => ({}));
    throw new Error(problem.detail || `The server answered ${response.status}.`);
  }
  return response.status === 204 ? null : response.json();
}

function bytes(value) {
  const units = ["B", "KB", "MB", "GB", "TB"];
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit++;
  }
  return `${unit === 0 ? value : value.toFixed(1)} ${units[unit]}`;
}

// A limit as stored: null for the default, -1 for none.
const limitText = limit => limit === null ? "Default" : limit < 0 ? "No limit" : bytes(limit);

function element(tag, text, className) {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (className) node.className = className;
  return node;
}

function button(text, action, className) {
  const node = element("button", text, className);
  node.type = "button";
  node.addEventListener("click", () => run(action));
  return node;
}

const person = user => user.name || user.email || `User ${user.id.slice(0, 8)}`;

async function change(method, path, body) {
  await api(method, path, body);
  await load();
}

const act = (user, what) => change("POST", `users/${user.id}/${what}`);

function fill(dialogGroup, input, limit) {
  const choice = limit === null ? "default" : limit < 0 ? "off" : "set";
  document.querySelector(`input[name="${dialogGroup}"][value="${choice}"]`).checked = true;
  // Not rounded, so that saving it unchanged gives back the same number of bytes.
  $(input).value = limit !== null && limit >= 0 ? limit / 2 ** 30 : "";
}

function read(dialogGroup, input) {
  const choice = document.querySelector(`input[name="${dialogGroup}"]:checked`).value;
  if (choice === "default") return null;
  if (choice === "off") return -1;
  const gigabytes = parseFloat($(input).value);
  if (!(gigabytes >= 0)) throw new Error("Enter a size in GB.");
  return Math.round(gigabytes * 2 ** 30);
}

let saveLimits;

function editLimits(title, storage, file, path) {
  $("limits-title").textContent = title;
  fill("storage", "storage-gb", storage);
  fill("file", "file-gb", file);
  saveLimits = () => change("PUT", path, {
    storageLimitBytes: read("storage", "storage-gb"),
    fileLimitBytes: read("file", "file-gb"),
  });
  $("limits").returnValue = "";
  $("limits-error").hidden = true;
  $("limits").showModal();
}

function renderOverview(overview) {
  const items = [
    ["Disk free", `${bytes(overview.diskFreeBytes)} of ${bytes(overview.diskTotalBytes)}`],
    ["Stored", bytes(overview.usedBytes)],
    ["Files", String(overview.files)],
    ["Users", String(overview.users)],
    ["Waiting", String(overview.pendingUsers)],
    ["Near their limit", String(overview.usersAtLimit)],
    ["Server version", overview.version],
  ];
  $("overview").replaceChildren(...items.map(([term, value]) => {
    const card = element("div");
    card.append(element("dt", term), element("dd", value));
    return card;
  }));
  $("disk-warning").hidden = !overview.diskFull;
  const none = limit => limit === null ? "no limit" : bytes(limit);
  $("everyone").textContent =
    `${none(overview.storageLimitBytes)} per user, ${none(overview.fileLimitBytes)} per file.`;
}

function renderUsers(users) {
  const waiting = users.filter(user => user.status === "pending");
  $("no-requests").hidden = waiting.length > 0;
  $("requests").replaceChildren(...waiting.map(user => {
    const row = element("li");
    const who = element("span", person(user));
    if (user.email && user.email !== person(user)) who.append(element("span", ` ${user.email}`, "muted"));
    const actions = element("span", undefined, "actions");
    actions.append(
      button("Approve", () => act(user, "approve"), "primary"),
      button("Decline", () => act(user, "decline")));
    row.append(who, actions);
    return row;
  }));

  $("users").replaceChildren(...users.filter(user => user.status !== "pending").map(user => {
    const row = element("tr");
    const who = element("td", person(user));
    if (user.email && user.email !== person(user)) who.append(element("div", user.email, "muted"));
    const status = element("td", user.isAdmin ? "admin" : user.status);
    if (user.encrypted) status.append(element("div", "encrypted", "muted"));
    if (user.eraseAt) status.append(element("div", `erased ${new Date(user.eraseAt).toLocaleDateString()}`, "muted"));
    const actions = element("td");
    const group = element("div", undefined, "actions");
    group.append(button("Limits", () => editLimits(
      `Limits for ${person(user)}`, user.storageLimitBytes, user.fileLimitBytes, `users/${user.id}/limits`)));
    if (user.status !== "approved") {
      group.append(button("Approve", () => act(user, "approve")));
    } else if (!user.isAdmin) {
      group.append(button("Remove", () => confirm(
        `Remove ${person(user)}?\n\n`
          + "They lose access at once and cannot download their files, contacts or calendar from this server "
          + `any more. After ${removedDays} days all of it is erased for good. Approving them again before then `
          + "gives it back.")
        ? act(user, "remove") : null, "danger"));
    }
    actions.append(group);
    row.append(
      who, status, element("td", String(user.files)), element("td", bytes(user.usedBytes)),
      element("td", limitText(user.storageLimitBytes)), element("td", limitText(user.fileLimitBytes)), actions);
    return row;
  }));
}

function showSignedOut() {
  $("signed-out").hidden = false;
  $("signed-in").hidden = true;
  $("refresh").hidden = true;
  $("sign-out").hidden = true;
}

// What an admin has set, not what is in effect: saving it unchanged must change nothing.
let everyoneLimits = { storageLimitBytes: null, fileLimitBytes: null };
let removedDays = 30;

async function load() {
  const [overview, users] = [await api("GET", "overview"), await api("GET", "users")];
  everyoneLimits = overview.setLimits;
  removedDays = overview.removedRetentionDays;
  renderOverview(overview);
  renderUsers(users);
  $("signed-out").hidden = true;
  $("signed-in").hidden = false;
  $("refresh").hidden = false;
  $("sign-out").hidden = false;
}

async function run(action) {
  show("");
  try {
    await action();
  } catch (error) {
    show(error.message);
  }
}

$("theme").value = localStorage.getItem("freehold-theme") || "system";
$("theme").addEventListener("change", event => {
  const theme = event.target.value;
  if (theme === "system") {
    localStorage.removeItem("freehold-theme");
    delete document.documentElement.dataset.theme;
  } else {
    localStorage.setItem("freehold-theme", theme);
    document.documentElement.dataset.theme = theme;
  }
});
$("sign-in").addEventListener("click", () => run(signIn));
$("sign-out").addEventListener("click", () => run(signOut));
$("refresh").addEventListener("click", () => run(load));
$("edit-everyone").addEventListener("click", () => editLimits(
  "Limits for everyone", everyoneLimits.storageLimitBytes, everyoneLimits.fileLimitBytes, "limits"));
// A size that cannot be read keeps the dialog open and says so there.
$("limits").querySelector("form").addEventListener("submit", event => {
  if (event.submitter.value !== "save") return;
  try {
    read("storage", "storage-gb");
    read("file", "file-gb");
  } catch (error) {
    event.preventDefault();
    $("limits-error").textContent = error.message;
    $("limits-error").hidden = false;
  }
});
$("limits").addEventListener("close", () => {
  if ($("limits").returnValue === "save") run(saveLimits);
});

run(async () => {
  await finishSignIn();
  if (store.getItem("access")) {
    try {
      await load();
      $("sign-out").hidden = false;
      return;
    } catch (error) {
      // Signed in, but perhaps not as an admin: offer to sign out.
      $("sign-out").hidden = !store.getItem("access");
      throw error;
    }
  }
  showSignedOut();
});
