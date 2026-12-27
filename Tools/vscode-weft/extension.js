// Copyright The Weft Engine contributors
// SPDX-License-Identifier: Apache-2.0
//
// The Weft extension for VS Code: it registers the debug type "weft". A Weft game has a Debug Adapter Protocol server inside it (Weft.Runtime --debug, or the editor's Debug > Luau debugger),
// so there is no adapter program to ship: this file only starts the game for a "launch" configuration, waits for its port, and tells VS Code to speak to that port.
// It uses nothing but the "vscode" module and Node's own modules: no npm packages, no build step.
"use strict";

const vscode = require("vscode");
const childProcess = require("child_process");
const path = require("path");

const DEFAULT_PORT = 4711;
const START_TIMEOUT_MS = 60000;

/** Games this window started, by debug session id, so that ending the session ends the game. */
const games = new Map();

/** The arguments of Weft.Runtime for a launch configuration. */
function runtimeArguments(config) {
    const args = ["--game", config.game, "--debug-port", String(config.port)];
    if (config.wait !== false) {
        args.push("--debug-wait");
    }
    if (config.user) {
        args.push("--user", config.user);
    }
    if (Array.isArray(config.args)) {
        args.push(...config.args.map(String));
    }
    return args;
}

/**
 * Starts the game of a launch configuration and resolves with the port its debugger listens on, once the game has said so in its log. The log is what is waited for, and not a connection to the port:
 * the debugger serves one client at a time, and a probe that connects would take the place of the real one. onStarted gets the process at once: the session can end while the game still starts.
 */
function startGame(config, output, onStarted) {
    const settings = vscode.workspace.getConfiguration("weft");
    const program = config.runtime || settings.get("runtimePath") || "Weft.Runtime";
    const args = runtimeArguments(config);
    output.appendLine(`> ${program} ${args.join(" ")}`);

    return new Promise((resolve, reject) => {
        const child = childProcess.spawn(program, args, { cwd: config.cwd || config.game, stdio: ["ignore", "pipe", "pipe"] });
        onStarted(child);
        let settled = false;
        let pending = "";
        const finish = (action, value) => {
            if (!settled) {
                settled = true;
                clearTimeout(timer);
                action(value);
            }
        };
        const timer = setTimeout(() => {
            child.kill();
            finish(reject, new Error(`The game did not open its debugger within ${START_TIMEOUT_MS / 1000} seconds. See the "Weft game" output.`));
        }, START_TIMEOUT_MS);

        const read = (data) => {
            const text = data.toString();
            output.append(text);
            pending = (pending + text).slice(-2000);
            const listening = /Luau debugger listening on 127\.0\.0\.1:(\d+)/.exec(pending);
            if (listening) {
                finish(resolve, Number(listening[1]));
            }
        };
        child.stdout.on("data", read);
        child.stderr.on("data", read);
        child.on("error", (error) => finish(reject, new Error(`Could not start ${program}: ${error.message}. Set "weft.runtimePath" to the path of Weft.Runtime.`)));
        child.on("exit", (code, signal) => {
            const how = signal || "exit code " + code;
            output.appendLine(`[the game ended: ${how}]`);
            finish(reject, new Error(`${program} ended (${how}) before its debugger was ready. See the "Weft game" output.`));
        });
    });
}

class WeftDebugConfigurationProvider {
    /** Fills in what a configuration leaves out, and offers a launch when there is no launch.json at all. */
    resolveDebugConfiguration(folder, config) {
        if (!config.type && !config.request && !config.name) {
            config.type = "weft";
            config.request = "launch";
            config.name = "Run the game and debug it";
        }
        config.port = Number(config.port) || DEFAULT_PORT;
        if (config.request === "launch" && !config.game) {
            config.game = folder ? folder.uri.fsPath : undefined;
            if (!config.game) {
                return vscode.window.showErrorMessage('Open the game\'s folder, or set "game" in the launch configuration.').then(() => undefined);
            }
        }
        if (config.request === "attach" && !config.host) {
            config.host = "127.0.0.1";
        }
        return config;
    }
}

class WeftDebugAdapterFactory {
    constructor(output) {
        this.output = output;
    }

    /** "attach" connects to a game that listens; "launch" starts one first. Both then speak the protocol over TCP. */
    async createDebugAdapterDescriptor(session) {
        const config = session.configuration;
        if (config.request === "launch") {
            config.game = path.resolve(config.game);
            const port = await startGame(config, this.output, (child) => games.set(session.id, child));
            return new vscode.DebugAdapterServer(port, "127.0.0.1");
        }
        return new vscode.DebugAdapterServer(config.port, config.host || "127.0.0.1");
    }
}

function activate(context) {
    const output = vscode.window.createOutputChannel("Weft game");
    context.subscriptions.push(
        output,
        vscode.debug.registerDebugConfigurationProvider("weft", new WeftDebugConfigurationProvider()),
        vscode.debug.registerDebugAdapterDescriptorFactory("weft", new WeftDebugAdapterFactory(output)),
        vscode.debug.onDidTerminateDebugSession((session) => {
            const game = games.get(session.id);
            if (game) {
                games.delete(session.id);
                game.kill();
            }
        }),
    );
}

function deactivate() {
    for (const game of games.values()) {
        game.kill();
    }
    games.clear();
}

module.exports = { activate, deactivate, runtimeArguments };
