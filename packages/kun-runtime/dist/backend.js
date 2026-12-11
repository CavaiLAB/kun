import { Context as UpstreamContext } from './vendor/cordis.js';
/** 上游负责插件 fork 与服务存储；Kun 的顺序、可见性和错误语义由适配层约束。 */
export class Backend {
    #root = new UpstreamContext();
    #next = 0;
    constructor() { this.#root.on('internal/error', () => { }); this.#root.on('internal/warning', () => { }); }
    start(apply, dispose) {
        let resolve, reject, cleanup;
        const ready = new Promise((yes, no) => { resolve = yes; reject = no; });
        const stop = () => cleanup ??= dispose();
        const fork = this.#root.plugin({ name: 'kun-entry-' + (++this.#next), apply(ctx) {
                ctx.effect(() => () => { void stop().catch(() => { }); });
                return Promise.resolve().then(apply).then(resolve, error => { reject(error); });
            } }, {});
        return { ready, stop: () => { fork.dispose(); return stop(); } };
    }
    store(value) { const id = 'kun-value-' + (++this.#next); const remove = this.#root.set(id, { value }); return { id, remove }; }
    get(id) { return this.#root.get(id)?.value; }
    async stop() { await this.#root.stop(); }
}
