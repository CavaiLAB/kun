import type { Context, PluginDefinition, PluginEntry, PluginState, RuntimeOptions, ScopeKey, ServiceKey } from './contracts.js';
/** 串行生命周期；内部 fork、作用域资源和服务值存放在固定的上游实现中。 */
export declare class PluginLoader {
    #private;
    private readonly options;
    constructor(options?: RuntimeOptions);
    getState(id: string, scope?: ScopeKey): PluginState;
    getFailure(id: string, scope?: ScopeKey): unknown;
    getContext(id: string, scope?: ScopeKey): Context;
    getPendingDependencies(id: string, scope?: ScopeKey): readonly ServiceKey[];
    dumpConfig(): readonly PluginEntry[];
    mount(definitions: readonly PluginDefinition[], signal?: AbortSignal): Promise<void>;
    unmount(id: string, scope?: ScopeKey): Promise<void>;
    reload(definition: PluginDefinition): Promise<void>;
    whenIdle(): Promise<void>;
    dispose(): Promise<void>;
}
