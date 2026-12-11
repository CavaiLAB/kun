import { Backend } from './backend.js';
import { ParallelDispatchError, RuntimeError, ServiceNotReadyError } from './errors.js';
const scopeValid = (scope) => { if (scope === 'global')
    return; const index = scope.indexOf(':'); if (!['tenant', 'app', 'agent-session'].includes(scope.slice(0, index)) || !scope.slice(index + 1).trim())
    throw new TypeError('scope 必须为 global 或有效的扁平 scope。'); };
const named = (key, name) => { if (!key.trim() || (name !== undefined && (!name.trim() || key.includes(':'))))
    throw new TypeError('服务键或具名注册名称无效。'); return name === undefined ? key : key + ':' + name; };
const identity = (entry) => JSON.stringify([entry.scope, entry.id]);
const conflict = (key, owner) => new RuntimeError('REGISTRATION_CONFLICT', { key, owner });
const once = (effect) => { let done = false; return () => { if (done)
    return; done = true; return effect(); }; };
const frozen = (value) => { if (value && typeof value === 'object') {
    for (const child of Object.values(value))
        frozen(child);
    Object.freeze(value);
} return value; };
/** 串行生命周期；内部 fork、作用域资源和服务值存放在固定的上游实现中。 */
export class PluginLoader {
    options;
    #backend = new Backend();
    #nodes = [];
    #services = [];
    #listeners = [];
    #restrictions = [];
    #tail = Promise.resolve();
    #disposed = false;
    #sequence = 0;
    #listenerSequence = 0;
    #waiters = new Set();
    #timer;
    constructor(options = {}) {
        this.options = options;
        const timeout = options.pendingTimeoutMs ?? 30000;
        if (options.onPending && timeout > 0) {
            this.#timer = setInterval(() => { for (const node of this.#nodes)
                if (node.state === 'Pending' && !node.warned && Date.now() - node.pendingSince >= timeout) {
                    node.warned = true;
                    options.onPending?.(node.entry, this.getPendingDependencies(node.entry.id, node.entry.scope));
                } }, Math.min(timeout, 1000));
        }
    }
    getState(id, scope = 'global') { return this.#node(id, scope).state; }
    getFailure(id, scope = 'global') { return this.#node(id, scope).failure; }
    getContext(id, scope = 'global') { const group = this.#node(id, scope).group; if (!group)
        throw new ServiceNotReadyError(); return group.context; }
    getPendingDependencies(id, scope = 'global') { const n = this.#node(id, scope); return n.inject.filter(key => !this.#find(key, scope)); }
    dumpConfig() { return Object.freeze(this.#nodes.filter(n => !n.removing).map(n => n.entry)); }
    mount(definitions, signal) {
        return this.#queue(async () => {
            if (this.#disposed)
                throw new Error('运行时已卸载。');
            signal?.throwIfAborted();
            const added = definitions.map(definition => ({ definition, entry: frozen(structuredClone(definition.entry)), inject: [...definition.plugin.inject ?? []], provides: [...definition.provides], state: 'Pending', dependencies: [], sequence: 0, removing: false, pendingSince: Date.now(), warned: false }));
            const all = [...this.#nodes, ...added];
            for (const node of added) {
                scopeValid(node.entry.scope);
                if (!node.entry.id.trim())
                    throw new TypeError('条目 id 不能为空。');
                if (all.some(n => n !== node && identity(n.entry) === identity(node.entry)))
                    throw conflict(node.entry.id, node.entry.id);
            }
            this.#validateGraph(all, added);
            this.#nodes.push(...added);
            try {
                await this.#reconcile(signal);
            }
            catch (error) {
                if (signal?.aborted) {
                    for (const n of added) {
                        n.removing = true;
                        if (n.group)
                            n.group.active = false;
                    }
                    this.#invalidate();
                    await this.#cleanPending();
                    for (const n of [...added].sort((a, b) => b.sequence - a.sequence))
                        await this.#stop(n);
                    this.#nodes = this.#nodes.filter(n => !added.includes(n));
                    this.#signal();
                }
                throw error;
            }
        });
    }
    unmount(id, scope = 'global') { return this.#queue(async () => { const node = this.#node(id, scope); node.removing = true; if (node.group)
        node.group.active = false; this.#invalidate(); await this.#cleanPending(); await this.#stop(node); this.#nodes = this.#nodes.filter(n => n !== node); this.#signal(); await this.#reconcile(); }); }
    async reload(definition) { await this.unmount(definition.entry.id, definition.entry.scope); await this.mount([definition]); }
    async whenIdle() { while (true) {
        const tail = this.#tail;
        await tail;
        if (tail === this.#tail)
            return;
    } }
    dispose() { return this.#queue(async () => { if (this.#disposed)
        return; this.#disposed = true; for (const node of this.#nodes)
        node.removing = true; if (this.#timer)
        clearInterval(this.#timer); for (const n of [...this.#nodes].sort((a, b) => b.sequence - a.sequence))
        await this.#stop(n); this.#nodes = []; this.#signal(); await this.#backend.stop(); }); }
    #node(id, scope) { const node = this.#nodes.find(n => n.entry.id === id && n.entry.scope === scope); if (!node)
        throw new ServiceNotReadyError(); return node; }
    #queue(action) { const next = this.#tail.then(action); this.#tail = next.catch(() => { }); return next; }
    #report(error) { try {
        this.options.onError?.(error);
    }
    catch { /* 诊断回调不能破坏隔离与撤销。 */ } }
    #signal() { for (const wake of this.#waiters)
        wake(); this.#waiters.clear(); }
    #notify() { this.#invalidate(); this.#signal(); if (!this.#disposed)
        void this.#queue(() => this.#reconcile()).catch(error => this.#report(error)); }
    #active(view, requester) { return !view.group.closed && (view.group.active || view.group === requester?.group); }
    #describe(service) { const index = service.key.indexOf(':'); return Object.freeze({ key: index < 0 ? service.key : service.key.slice(0, index), name: index < 0 ? '' : service.key.slice(index + 1), scope: service.view.scope, ownerEntryId: service.view.group.entry.id, value: this.#backend.get(service.storage) }); }
    #describeListener(listener) { return Object.freeze({ key: listener.event.name, name: listener.name, scope: listener.view.scope, ownerEntryId: listener.view.group.entry.id, value: this.#backend.get(listener.storage) }); }
    #kept(registration, scope, requester) {
        if (registration.scope !== 'global')
            return true;
        for (const restriction of this.#restrictions)
            if (restriction.scope === scope && this.#active(restriction.view, requester))
                try {
                    if (!restriction.keep(registration))
                        return false;
                }
                catch (error) {
                    this.#report(error);
                    return false;
                }
        return true;
    }
    #visible(scope, requester) { const active = this.#services.filter(s => this.#active(s.view, requester)); const local = active.filter(s => scope !== 'global' && s.view.scope === scope); return [...local, ...active.filter(s => s.view.scope === 'global' && !local.some(l => l.key === s.key) && this.#kept(this.#describe(s), scope, requester))]; }
    #find(key, scope, requester) { return this.#visible(scope, requester).find(s => s.key === key); }
    #listenerVisible(listener, scope) {
        if (!this.#listeners.includes(listener) || !this.#active(listener.view))
            return false;
        if (scope !== 'global' && listener.view.scope === scope)
            return true;
        return listener.view.scope === 'global' && this.#kept(this.#describeListener(listener), scope) && !this.#listeners.some(l => scope !== 'global' && l.view.scope === scope && this.#active(l.view) && l.event.name === listener.event.name && l.name === listener.name);
    }
    #definition(event) { const old = this.#listeners.find(l => l.event.name === event.name); if (old && old.event !== event)
        throw conflict(event.name, old.view.group.entry.id); }
    #validateGraph(all, added) {
        const edges = new Map();
        for (const node of all) {
            const dependencies = [];
            for (const key of node.inject) {
                const provider = all.find(n => n.entry.scope === node.entry.scope && n.provides.includes(key)) ?? all.find(n => n.entry.scope === 'global' && n.provides.includes(key));
                if (!provider) {
                    if (!added.includes(node))
                        continue;
                    throw new RuntimeError('DEPENDENCY_MISSING', { key, entry: node.entry.id }, '/entries/' + node.entry.id.replaceAll('~', '~0').replaceAll('/', '~1') + '/inject');
                }
                dependencies.push(provider);
            }
            edges.set(node, dependencies);
        }
        const visited = new Set(), stack = [];
        const visit = (node) => { const index = stack.indexOf(node); if (index >= 0)
            throw new RuntimeError('DEPENDENCY_CYCLE', { cycle: [...stack.slice(index), node].map(n => n.entry.id).join(' → ') }, '/entries/' + node.entry.id.replaceAll('~', '~0').replaceAll('/', '~1') + '/inject'); if (visited.has(node))
            return; visited.add(node); stack.push(node); for (const dep of edges.get(node) ?? [])
            visit(dep); stack.pop(); };
        for (const node of all)
            visit(node);
    }
    // Applying 条目按与 Ready 相同的判据失效：依赖在其它条目看来已被撤销、替换或隐藏，本次 apply 作废；它自己的注册与 restriction 尚未对外生效，自身造成的可见性变化仍由 apply 后的自检判为 Failed。
    #invalidate() { let changed; do {
        changed = false;
        for (const node of this.#nodes)
            if ((node.state === 'Ready' || node.state === 'Applying') && !node.removing && !node.dependencies.every(d => this.#find(d.key, node.entry.scope) === d)) {
                node.group.active = false;
                node.state = 'Pending';
                node.pendingSince = Date.now();
                node.warned = false;
                changed = true;
            }
    } while (changed); }
    async #cleanPending() { for (const n of this.#nodes.filter(n => n.state === 'Pending' && n.group).sort((a, b) => b.sequence - a.sequence))
        await this.#stop(n); }
    async #stop(node) { const group = node.group; if (!group)
        return; group.active = false; group.closed = true; this.#signal(); try {
        await group.backend?.stop();
    }
    catch (error) {
        node.failure = node.failure ? new AggregateError([node.failure, error], '撤销失败') : error;
        this.#report(error);
    }
    finally {
        node.group = undefined;
    } }
    async #disposeEffects(group) { const errors = []; for (const effect of group.effects.splice(0).reverse())
        try {
            await effect();
        }
        catch (error) {
            errors.push(error);
        } if (errors.length)
        throw new AggregateError(errors, '副作用撤销失败。'); }
    async #reconcile(signal) {
        while (!this.#disposed) {
            await this.#cleanPending();
            // 清理等待撤销期间，别的调用方可能经 replace、撤销或 restriction 又让依赖者回到 Pending；旧 group 撤销完之前不能重新 apply，否则旧效果与旧注册泄漏，新 apply 的 provide 还会撞冲突。
            if (this.#nodes.some(n => n.state === 'Pending' && n.group))
                continue;
            const node = this.#nodes.find(n => !n.removing && n.state === 'Pending' && n.inject.every(k => this.#find(k, n.entry.scope)));
            if (!node)
                return;
            signal?.throwIfAborted();
            const group = { entry: node.entry, active: false, closed: false, effects: [], ordinals: new Map() };
            group.context = this.#context({ group, scope: node.entry.scope });
            node.group = group;
            node.dependencies = node.inject.map(k => this.#find(k, node.entry.scope));
            node.state = 'Applying';
            node.sequence = ++this.#sequence;
            try {
                group.backend = this.#backend.start(() => Promise.resolve(node.definition.plugin.apply(group.context, node.entry.config)), () => this.#disposeEffects(group));
                await group.backend.ready;
                signal?.throwIfAborted();
                // apply 期间依赖被其它条目撤销或替换时 #invalidate 已把它放回 Pending：本次结果作废，下一轮先撤销再重来（state 可能在 await 期间被改写，按 PluginState 读取）。
                if (node.state === 'Pending')
                    continue;
                if (!node.provides.every(k => this.#services.some(s => s.key === k && s.view.scope === node.entry.scope && s.view.group === group)))
                    throw new Error('条目未注册声明的 provides。');
                if (!node.dependencies.every(d => this.#find(d.key, node.entry.scope, { group, scope: node.entry.scope }) === d))
                    throw new Error('Apply 期间改变了自身依赖可见性。');
                node.state = 'Ready';
                group.active = true;
                this.#notify();
            }
            catch (error) {
                if (!signal?.aborted && node.state === 'Pending')
                    continue;
                node.failure = error;
                node.state = 'Failed';
                await this.#stop(node);
                if (signal?.aborted)
                    throw error;
            }
        }
    }
    #context(view) {
        const loader = this;
        const ensure = () => { if (view.group.closed)
            throw new Error('上下文已卸载。'); };
        const addEffect = (effect) => { ensure(); view.group.effects.push(once(effect)); };
        const track = (cleanup) => { ensure(); const remove = once(() => { view.group.effects = view.group.effects.filter(effect => effect !== remove); return cleanup(); }); view.group.effects.push(remove); return remove; };
        const target = {
            get entry() { return view.group.entry; }, get scope() { return view.scope; },
            provide(key, ...args) {
                ensure();
                const name = args.length === 2 ? args[0] : undefined;
                const value = args.length === 2 ? args[1] : args[0];
                if (value === null || value === undefined)
                    throw new TypeError('注册值不能为 null 或 undefined。');
                const full = named(key, name);
                const old = loader.#services.find(s => s.key === full && s.view.scope === view.scope);
                if (old)
                    throw conflict(full, old.view.group.entry.id);
                const stored = loader.#backend.store(value);
                let service = { key: full, view, storage: stored.id, remove: stored.remove }, revoked = false;
                loader.#services.push(service);
                const remove = track(() => { revoked = true; loader.#services = loader.#services.filter(s => s !== service); service.remove(); loader.#notify(); });
                loader.#notify();
                // 原位换成新注册且不让出事件循环：读取方只看到旧值或新值；新身份让依赖者按撤销后再登记的语义失效。
                return Object.assign(remove, { replace(next) { ensure(); if (revoked)
                        throw new Error('注册已撤销。'); if (next === null || next === undefined)
                        throw new TypeError('注册值不能为 null 或 undefined。'); const previous = service, stored = loader.#backend.store(next); service = { key: full, view, storage: stored.id, remove: stored.remove }; loader.#services = loader.#services.map(s => s === previous ? service : s); previous.remove(); loader.#notify(); } });
            },
            tryInject(key, name) { ensure(); const service = loader.#find(named(key, name), view.scope, view); return service ? loader.#backend.get(service.storage) : undefined; },
            inject(key, name) { const value = target.tryInject(key, name); if (value === undefined)
                throw name === undefined ? new ServiceNotReadyError() : new RuntimeError('NOT_FOUND'); return value; },
            async whenReady(key, signal) { while (true) {
                ensure();
                signal?.throwIfAborted();
                const value = target.tryInject(key);
                if (value !== undefined)
                    return value;
                await new Promise((resolve, reject) => { const done = () => { signal?.removeEventListener('abort', abort); loader.#waiters.delete(done); resolve(); }; const abort = () => { loader.#waiters.delete(done); reject(signal.reason); }; if (signal?.aborted) {
                    reject(signal.reason);
                    return;
                } loader.#waiters.add(done); signal?.addEventListener('abort', abort, { once: true }); });
            } },
            effect: addEffect,
            scoped(scope) { ensure(); scopeValid(scope); return loader.#context({ group: view.group, scope }); },
            restrict(scope, keep) { ensure(); scopeValid(scope); if (scope === 'global')
                throw new TypeError('restriction 目标不能为 global。'); const row = { view, scope, keep }; loader.#restrictions.push(row); const remove = track(() => { loader.#restrictions = loader.#restrictions.filter(r => r !== row); loader.#notify(); }); loader.#notify(); return remove; },
            list(key) { ensure(); return Object.freeze([...loader.#visible(view.scope, view).map(s => loader.#describe(s)), ...loader.#listeners.filter(l => loader.#listenerVisible(l, view.scope)).map(l => loader.#describeListener(l))].filter(r => r.key === key)); },
            on(event, mode, handler, priority = 0) { ensure(); if (!event?.name?.trim() || typeof handler !== 'function')
                throw new TypeError('事件或监听器无效。'); if (mode !== event.mode)
                throw new TypeError('调用点事件模式与 Definition 不一致。'); if (!Number.isFinite(priority))
                throw new TypeError('priority 无效。'); loader.#definition(event); const ordinal = view.group.ordinals.get(event.name) ?? 0; view.group.ordinals.set(event.name, ordinal + 1); const stored = loader.#backend.store(handler); const row = { event: event, view, name: view.group.entry.id + '/' + ordinal, priority, sequence: ++loader.#listenerSequence, storage: stored.id, remove: stored.remove }; loader.#listeners.push(row); const remove = track(() => { loader.#listeners = loader.#listeners.filter(l => l !== row); row.remove(); }); return remove; },
            async dispatch(event, payload, terminal, signal) {
                ensure();
                signal?.throwIfAborted();
                loader.#definition(event);
                const listeners = loader.#listeners.filter(l => l.event.name === event.name && loader.#listenerVisible(l, view.scope)).sort((a, b) => b.priority - a.priority || a.sequence - b.sequence);
                const handler = (listener) => loader.#backend.get(listener.storage);
                const next = async (index) => { signal?.throwIfAborted(); while (index < listeners.length && !loader.#listenerVisible(listeners[index], view.scope))
                    index++; if (index === listeners.length) {
                    if (terminal)
                        return terminal();
                    if (event.terminal)
                        return event.terminal(payload);
                    throw new TypeError('waterfall 必须指定链尾。');
                } return await handler(listeners[index])(payload, () => next(index + 1)); };
                if (event.mode === 'waterfall')
                    return next(0);
                if (event.mode === 'parallel') {
                    const outcomes = await Promise.all(listeners.map(async (listener) => { try {
                        signal?.throwIfAborted();
                        if (!loader.#listenerVisible(listener, view.scope))
                            return { success: false };
                        return { success: true, value: await handler(listener)(payload, () => Promise.reject(new Error('非 waterfall 事件不能使用 next。'))) };
                    }
                    catch (error) {
                        return { success: false, error };
                    } }));
                    const partial = outcomes.filter(o => o.success).map(o => o.value);
                    const failed = outcomes.filter(o => 'error' in o).map(o => o.error);
                    if (failed.length)
                        throw new ParallelDispatchError(failed, partial);
                    return partial;
                }
                const results = [];
                for (const listener of listeners) {
                    signal?.throwIfAborted();
                    if (!loader.#listenerVisible(listener, view.scope))
                        continue;
                    try {
                        const value = await handler(listener)(payload, () => Promise.reject(new Error('非 waterfall 事件不能使用 next。')));
                        if (event.mode === 'bail' && value !== null && value !== undefined)
                            return value;
                        if (event.mode === 'serial')
                            results.push(value);
                    }
                    catch (error) {
                        if (event.mode !== 'emit')
                            throw error;
                        loader.#report(error);
                    }
                }
                return (event.mode === 'serial' ? results : undefined);
            }
        };
        return new Proxy(target, { get(object, key) { if (key === 'then')
                return undefined; if (Reflect.has(object, key))
                return Reflect.get(object, key); return typeof key === 'string' ? target.inject(key) : undefined; }, set() { throw new TypeError('上下文为只读；使用 provide 注册服务。'); } });
    }
}
