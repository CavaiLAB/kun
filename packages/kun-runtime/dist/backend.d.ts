import type { Disposer } from './contracts.js';
export interface BackendScope {
    readonly ready: Promise<void>;
    stop(): Promise<void>;
}
/** 上游负责插件 fork 与服务存储；Kun 的顺序、可见性和错误语义由适配层约束。 */
export declare class Backend {
    #private;
    constructor();
    start(apply: () => Promise<void>, dispose: () => Promise<void>): BackendScope;
    store(value: unknown): {
        id: string;
        remove: Disposer;
    };
    get(id: string): unknown;
    stop(): Promise<void>;
}
