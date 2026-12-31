/**
 * What the runner changes in Vivari's own files. Each is a piece of @vivari/core 1.14.2 as published
 * (MIT, © Duc Trung Mai); an upgrade that words one differently fails the build here.
 */

/** Replaces each `from`, which must be there exactly once. */
export function patch(source, changes) {
  for (const [from, to] of changes) {
    if (source.split(from).length !== 2) throw new Error(`Vivari's code is not what scripts/patch.mjs changes: ${from.slice(0, 120)}`);
    source = source.replace(from, () => to);
  }
  return source;
}

/**
 * Every question about a file is a blocking call to another thread, about 0.1 ms, and a dev server
 * asks 170,000 times, mostly for files that are not there. What is in node_modules is known and does
 * not change while a server runs (src/install.ts lists it), so a process answers those itself.
 * Folders whose name starts with a dot are left out: tools write there.
 */
const TREE = `const __tree = {
	root: "/site/node_modules",
	entries: null,
	names: null,
	manifests: new Map(),
	site: { kind: "dir", size: 1, mode: 493, mtimeMs: 1e12, atimeMs: 1e12, ino: 1e9 - 1, nlink: 1 },
	gone: Object.assign(new Error("ENOENT"), { code: "ENOENT" }),
	load(sys) {
		this.entries = new Map();
		this.names = new Map();
		let text = "";
		try {
			const fd = sys.open(this.root + "/.dcms-tree", 0, 0);
			const decoder = new TextDecoder();
			for (let at = 0; ; ) {
				const chunk = sys.fdRead(fd, 512 * 1024, at);
				if (!chunk.length) break;
				at += chunk.length;
				text += decoder.decode(chunk, { stream: true });
			}
			sys.close(fd);
		} catch {
			this.entries = null;
			this.root = null;
			return;
		}
		let ino = 1e9;
		for (const line of text.split("\\n")) {
			const space = line.indexOf(" ");
			const path = "/site/" + line.slice(space + 1);
			const kind = line[0] === "d" ? "dir" : "file";
			this.entries.set(path, { kind, size: +line.slice(2, space), mode: line[1] === "1" ? 493 : 420, mtimeMs: 1e12, atimeMs: 1e12, ino: ino++, nlink: 1 });
			if (kind === "dir") this.names.set(path, []);
			const slash = path.lastIndexOf("/");
			this.names.get(path.slice(0, slash))?.push(path.slice(slash + 1));
		}
	},
	/** What is at the path, null when nothing is, undefined when only the file system knows. */
	at(path, sys) {
		if (typeof path !== "string" || this.root === null) return void 0;
		if (path === "/site" || path === this.root) return this.site;
		if (path.startsWith("/node_modules")) return path.length === 13 || path[13] === "/" ? null : void 0;
		if (!path.startsWith(this.root) || path[this.root.length] !== "/" || path[this.root.length + 1] === "." || path.includes("//") || path.includes("/./") || path.includes("/../") || /\\/\\.{0,2}$/.test(path)) return void 0;
		if (this.entries === null) {
			if (!sys) return void 0;
			this.load(sys);
			if (this.root === null) return void 0;
		}
		return this.entries.get(path) ?? null;
	}
};
`;

/**
 * A package's module is rewritten for Vivari's loader every time it is loaded: a second for TypeScript,
 * Vite and Angular's compiler. The large ones are kept instead, in a folder that outlives the page and
 * that src/runner.ts empties when the packages change. A leading 0 stands for "nothing to rewrite".
 */
const REWRITES = `let __files = null;
function __kept(what, source, filename, rewrite) {
	if (__files === null || source.length < 1e5 || !__tree.at(filename)) return rewrite();
	const at = "/home/user/.cache/modules/" + what + source.length + filename.replaceAll("/", "+");
	try {
		const text = __files.readFileSync(at, "utf8");
		return text[0] === "0" ? null : text.slice(1);
	} catch {}
	const text = rewrite();
	const half = at + "." + Math.random();
	try {
		__files.writeFileSync(half, text === null ? "0" : "1" + text);
		__files.renameSync(half, at);
	} catch {}
	return text;
}
`;

const known = (name, value, call) => [
  `		${name}: (p) => ${call},`,
  `		${name}: (p) => {
			const at = __tree.at(p, this_);
			return at === void 0 ? ${call} : ${value};
		},`,
];

export const processWorker = [
  ['function createSyscalls({ ctrl, data, notify, onSignal = null }) {', `${TREE}function createSyscalls({ ctrl, data, notify, onSignal = null }) {`],
  ['	return {\n		readFile: (p) => call(1, encodeRequest([b(p)])),', '	const missing = () => {\n		throw __tree.gone;\n	};\n	const this_ = {\n		readFile: (p) => {\n			const at = __tree.at(p, this_);\n			if (at === null) missing();\n			if (!at || !p.endsWith("/package.json")) return call(1, encodeRequest([b(p)]));\n			// Read again for every file of the package.\n			let bytes = __tree.manifests.get(p);\n			if (!bytes) __tree.manifests.set(p, bytes = call(1, encodeRequest([b(p)])));\n			return bytes.slice();\n		},'],
  ['		readStdin: () => call(34, encodeRequest([b("{}")]))\n	};\n}', '		readStdin: () => call(34, encodeRequest([b("{}")]))\n	};\n	return this_;\n}'],
  known('exists', 'at !== null', 'call(3, encodeRequest([b(p)]))[0] === 1'),
  known('stat', 'at ?? missing()', 'JSON.parse(decodeBytes(call(6, encodeRequest([b(p)]))))'),
  known('lstat', 'at ?? missing()', 'JSON.parse(decodeBytes(call(7, encodeRequest([b(p)]))))'),
  ['		readdir: (p) => {\n			const t = decodeBytes(call(4,', '		readdir: (p) => {\n			if ((__tree.at(p, this_) ?? 0) && __tree.names.has(p)) return __tree.names.get(p).slice();\n			const t = decodeBytes(call(4,'],
  // Asking without an error for "no": building one, with its stack, costs more than the question.
  ['		internalModuleStat(path) {\n', '		internalModuleStat(path) {\n			const at = __tree.at(path);\n			if (at !== void 0) return at === null ? -2 : at.kind === "dir" ? 1 : 0;\n'],
  ['	const isFile = (p) => {\n		try {\n			return fs.statSync(p).isFile();\n		} catch {\n			return false;\n		}\n	};\n	const EXTS = [', '	const isFile = (p) => {\n		const at = __tree.at(p);\n		if (at !== void 0) return at?.kind === "file";\n		try {\n			return fs.statSync(p).isFile();\n		} catch {\n			return false;\n		}\n	};\n	const EXTS = ['],
  // Node looks in a folder of packages only when it is there.
  ['			if (path.basename(cur) !== "node_modules") dirs.push(path.join(cur, "node_modules"));\n			const parent = path.dirname(cur);\n			if (parent === cur) break;', '			if (path.basename(cur) !== "node_modules" && __tree.at(path.join(cur, "node_modules")) !== null) dirs.push(path.join(cur, "node_modules"));\n			const parent = path.dirname(cur);\n			if (parent === cur) break;'],
  ['function rewriteCjsDynamicImport(source, filename) {', `${REWRITES}function rewriteCjsDynamicImport(source, filename) {\n	return __kept("c", source, filename, () => __rewriteCjs(source, filename));\n}\nfunction __rewriteCjs(source, filename) {`],
  ['function transpileEsm(source, filename, { lateBindingGuard = false } = {}) {', 'function transpileEsm(source, filename, options) {\n	return __kept(options?.lateBindingGuard ? "g" : "e", source, filename, () => __transpileEsm(source, filename, options));\n}\nfunction __transpileEsm(source, filename, { lateBindingGuard = false } = {}) {'],
  ['function createModuleSystem({ fs, path, builtins, process, globals, nodeModules }) {\n', 'function createModuleSystem({ fs, path, builtins, process, globals, nodeModules }) {\n	__files = fs;\n'],
];

/** src/kept.ts: a frame opened at its mark gets the page as it was last built, before Vivari runs. */
const KEPT = `const __frames = new Set();
async function __keptPage({ request, resultingClientId, clientId }) {
	if (request.method !== "GET") return;
	if (request.mode === "navigate") {
		if (!new URL(request.url).searchParams.has("__kept")) return;
		__frames.add(resultingClientId);
		return caches.match("/page/html", { cacheName: "page" });
	}
	// The set is gone when the browser has restarted this worker; a client's address stays the first one.
	if (!__frames.has(clientId) && !(await clients.get(clientId))?.url.includes("?__kept")) return;
	// Angular asks its server for each component's changes since the page was built: there are none.
	if (request.url.includes("/@ng/component?")) return new Response("", { headers: { "content-type": "text/javascript" } });
	return caches.match(request.url, { cacheName: "page", ignoreVary: true });
}
`;

export const serviceWorker = [
  ['async function handlePreview(event, port, path, keepPrefix) {\n', `${KEPT}async function handlePreview(event, port, path, keepPrefix) {\n	const kept = await __keptPage(event);\n	if (kept) return kept;\n`],
  // Pictures and stylesheets of other sites, which seldom say who may embed them. Safari has no such mode.
  [
    'respHeaders.set("Cross-Origin-Resource-Policy", "same-origin");\n    respHeaders.set("Cross-Origin-Embedder-Policy", "require-corp");',
    'respHeaders.set("Cross-Origin-Resource-Policy", "same-origin");\n    respHeaders.set("Cross-Origin-Embedder-Policy", /chrom|firefox/i.test(navigator.userAgent) ? "credentialless" : "require-corp");',
  ],
];
