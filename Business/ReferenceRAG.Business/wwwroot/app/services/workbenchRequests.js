// Each owner has independent slots. Only equivalent in-flight reads share a transport.
const requests = new Map();
const resetListeners = new Set();
let epoch = 0;
export function onSessionReset(fn) {
    resetListeners.add(fn);
    return () => resetListeners.delete(fn);
}
export function invalidateSession() {
    epoch++;
    for (const entry of requests.values()) entry.controller.abort();
    requests.clear();
    for (const reset of resetListeners) reset();
}
export function createReader() {
    const slots = new Map();
    function release(slot) {
        const token = slots.get(slot);
        if (!token) return;
        slots.delete(slot);
        const { key, entry } = token;
        if (--entry.count === 0 && requests.get(key) === entry) {
            requests.delete(key);
            entry.controller.abort();
        }
    }
    async function read(slot, key, load) {
        let entry = requests.get(key);
        if (!entry) {
            const controller = new AbortController();
            entry = { controller, count: 0 };
            entry.promise = Promise.resolve().then(() => {
                controller.signal.throwIfAborted();
                return load(controller.signal);
            }).finally(() => {
                if (requests.get(key) === entry) requests.delete(key);
            });
            requests.set(key, entry);
        }
        entry.count++;
        release(slot);
        const token = { entry, key, epoch };
        slots.set(slot, token);
        try {
            return await entry.promise;
        } finally {
            // IPC may complete even after abort.
            if (slots.get(slot) !== token || token.epoch !== epoch) {
                if (slots.get(slot) === token) release(slot);
                throw new DOMException('Superseded', 'AbortError');
            }
            release(slot);
        }
    }
    return { read, release, clear() { for (const slot of slots.keys()) release(slot); } };
}

export const terminal = status => ['Completed', 'Failed', 'Cancelled', 'BudgetExceeded', 'PartialSuccess', 'Reconciling'].includes(status);

export function createPoller(load, schedule = setTimeout, cancel = clearTimeout) {
    const runs = new Map();
    async function tick(id, state) {
        if (state.busy || state.done || runs.get(id) !== state) return;
        cancel(state.timer);
        state.busy = true;
        try {
            const data = await load(id, state.controller.signal);
            if (runs.get(id) !== state) return;
            const run = data.run ?? data;
            const status = run.status;
            const progress = [status, run.completedSteps].join(':');
            state.delay = state.progress === progress ? Math.min(10000, state.delay * 2) : 1200;
            state.progress = progress;
            state.failures = 0;
            state.done = terminal(status);
            state.latest = run;
            for (const listener of state.listeners) listener(run);
        } catch (error) {
            if (runs.get(id) !== state) return;
            state.failures++;
            state.delay = Math.min(10000, state.delay * 2);
            if (state.failures >= 3 || [401, 403, 404].includes(error.status)) {
                state.failures = 3;
                for (const listener of state.listeners) listener(null, error);
            }
        } finally {
            state.busy = false;
            if (runs.get(id) === state && !state.done && state.failures < 3) {
                state.timer = schedule(() => tick(id, state), state.delay);
            }
        }
    }
    function release(id, state) {
        runs.delete(id);
        cancel(state.timer);
        state.controller.abort();
    }
    return {
        subscribe(id, listener) {
            let state = runs.get(id);
            if (!state) {
                state = { listeners: new Set(), controller: new AbortController(), delay: 1200, failures: 0 };
                runs.set(id, state);
            }
            state.listeners.add(listener);
            if (state.latest) listener(state.latest);
            if (state.listeners.size === 1) tick(id, state);
            return () => {
                state.listeners.delete(listener);
                if (!state.listeners.size && runs.get(id) === state) release(id, state);
            };
        },
        refresh(id) {
            const state = runs.get(id);
            if (state) return tick(id, state);
        },
        clear() { for (const [id, state] of runs) release(id, state); }
    };
}

// Delay noisy filters only. Explicit submissions bypass the delay.
export function debounceFilter(fn, delay = 250, maxWait = 1000) {
    let tail, deadline;
    function cancel() {
        clearTimeout(tail);
        clearTimeout(deadline);
        tail = deadline = undefined;
    }
    function flush() {
        cancel();
        fn();
    }
    return {
        queue() {
            clearTimeout(tail);
            tail = setTimeout(flush, delay);
            deadline ??= setTimeout(flush, maxWait);
        },
        cancel, flush
    };
}

// Bound costly analysis requests independently from Chat and lightweight reads.
export function createLimiter(limit) {
    let active = 0;
    const queue = [];
    function drain() {
        while (active < limit && queue.length) {
            const { signal, load, resolve, reject } = queue.shift();
            if (signal.aborted) {
                reject(signal.reason);
                continue;
            }
            active++;
            Promise.resolve().then(load).then(resolve, reject).finally(() => {
                active--;
                drain();
            });
        }
    }
    return (signal, load) => new Promise((resolve, reject) => {
        queue.push({ signal, load, resolve, reject });
        drain();
    });
}
