// Run explicitly with the installed DSH package directory. No browser, user
// profile or existing server is involved. Only our child owns the test port.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import { once } from "node:events";
import { cp, mkdir, mkdtemp, rm } from "node:fs/promises";
import { createRequire } from "node:module";
import { createServer } from "node:net";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";

assert.ok(process.argv[2], "Pass the installed @deepseek-ai/dsh directory as the first argument");
const dsh = resolve(process.argv[2]);
const requireDsh = createRequire(join(dsh, "package.json"));
const WebSocket = requireDsh("ws");
const { PROFILE_TEMPLATES } = requireDsh("@deepseek-ai/dsh-official-bundles");
const { initProfile } = requireDsh("@deepseek-ai/dsh-app-boot");
const root = resolve(import.meta.dirname, "..");
const home = await mkdtemp(join(tmpdir(), "dsh-watchdog-"));
const profile = join(home, "profiles", "web");
const work = join(home, "work");
const clients = new Set();
let child;

async function page(url) {
	const response = await fetch(url, { redirect: "manual", signal: AbortSignal.timeout(8000) });
	assert.equal(response.status, 303, "test profile login failed");
	const cookie = response.headers.getSetCookie()[0].split(";")[0];
	const socket = new WebSocket("ws://" + url.host + "/api/remote.mux", {
		origin: url.origin, headers: { Cookie: cookie }, handshakeTimeout: 8000,
	});
	clients.add(socket);
	socket.once("close", () => clients.delete(socket));
	await once(socket, "open");
	const ready = once(socket, "message", { signal: AbortSignal.timeout(8000) });
	socket.send(JSON.stringify({ type: "open", streamId: randomUUID(), endpoint: "$events", payload: { args: {} } }));
	const frame = JSON.parse((await ready)[0]);
	assert.equal(frame.value?.type, "ready", "DSH did not establish an event stream");
	return socket;
}

try {
	await mkdir(work);
	initProfile(profile, [...PROFILE_TEMPLATES.web.bundles, "dsh-auto-shutdown"]);
	const dest = join(profile, "node_modules", "dsh-auto-shutdown");
	await mkdir(dest, { recursive: true });
	for (const file of ["package.json", "lib", "cordis.patch.yml"]) {
		await cp(join(root, file), join(dest, file), { recursive: true });
	}
	const portProbe = createServer();
	portProbe.listen(0, "127.0.0.1");
	await once(portProbe, "listening");
	const { port } = portProbe.address();
	portProbe.close();
	await once(portProbe, "close");
	const env = { DSH_HOME: home, NO_PROXY: "localhost,127.0.0.1" };
	for (const key of ["PATH","SystemRoot","WINDIR","COMSPEC","TEMP","TMP","PATHEXT","LOCALAPPDATA","APPDATA","USERPROFILE","ProgramFiles","ProgramFiles(x86)"]) {
		if (process.env[key]) env[key] = process.env[key];
	}
	child = spawn(process.execPath, [join(dsh, "lib", "bin.js"), "web", "--no-open", "--port", String(port)], {
		cwd: work, env, windowsHide: true, stdio: ["ignore","pipe","pipe"],
	});
	const exit = once(child, "exit");
	let stdout = "", stderr = "";
	child.stdout.on("data", chunk => { stdout += chunk; });
	child.stderr.on("data", chunk => { stderr += chunk; });
	const deadline = Date.now() + 150000;
	let address;
	while (!address && Date.now() < deadline && child.exitCode === null) {
		await delay(100);
		address = stdout.match(/http:\/\/127\.0\.0\.1:\d+\/\?token=[\w-]+/)?.[0];
	}
	if (!address || !stderr.includes("auto-shutdown: active")) {
		console.error(stderr.replace(/token=[^\s]+/g, "token=[hidden]").slice(-1400));
		throw new Error("Isolated DSH did not become ready with the watchdog enabled");
	}
	const url = new URL(address);
	assert.equal(url.port, String(port));
	console.log("Isolated DSH ready, watchdog active");
	const a = await page(url), b = await page(url);
	await delay(1250);
	a.close();
	await delay(6200);
	assert.equal(b.readyState, WebSocket.OPEN);
	assert.equal(child.exitCode, null);
	assert.ok(!stderr.includes("web UI disconnected"));
	console.log("Remaining page kept the host alive");
	b.close();
	await delay(2250);
	const c = await page(url);
	await delay(4300);
	assert.equal(c.readyState, WebSocket.OPEN);
	assert.ok(!stderr.includes("web UI disconnected"));
	console.log("Reconnection within grace period cancelled shutdown");
	const start = Date.now();
	c.close();
	const [code] = await Promise.race([exit, delay(24000, [], { ref: false })]);
	assert.equal(code, 0, "Isolated DSH did not exit cleanly");
	assert.ok(Date.now() - start >= 4900);
	assert.equal(stderr.split("web UI disconnected").length - 1, 1);
	assert.ok(!stderr.includes("exit window unavailable"), "Exit window handshake failed");
	console.log("Last disconnect triggered one clean shutdown after " + (Date.now() - start) + " ms");
} finally {
	for (const socket of clients) socket.terminate();
	if (child?.pid && child.exitCode === null && !child.signalCode) {
		const stopped = once(child, "exit");
		child.kill();
		await stopped;
	}
	await rm(home, { recursive: true, force: true, maxRetries: 4, retryDelay: 350 });
}
