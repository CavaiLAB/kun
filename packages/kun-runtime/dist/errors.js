import { errorCatalog } from './error-catalog.js';
/** 使用冻结目录中的错误码，过滤与不存在共用 NOT_FOUND。 */
export class RuntimeError extends Error {
    code;
    pointer;
    args;
    constructor(code, args = {}, pointer) {
        super(code);
        this.code = code;
        this.pointer = pointer;
        this.name = 'RuntimeError';
        this.args = Object.freeze({ ...args });
    }
    toDetail(traceId = globalThis.crypto.randomUUID().replaceAll('-', ''), language = 'zh-CN') {
        if (!/^[0-9a-f]{32}$/.test(traceId))
            throw new TypeError('trace-id 必须是 32 位十六进制字符串。');
        const definition = errorCatalog[this.code];
        const message = definition.message[language].replace(/\{([^}]+)\}/g, (_, key) => this.args[key] ?? '{' + key + '}');
        return { type: definition.type, title: definition.title[language], status: definition.status, code: this.code, message, detail: message, trace_id: traceId, ...(this.pointer ? { pointer: this.pointer } : {}) };
    }
}
export class ServiceNotReadyError extends RuntimeError {
    constructor() { super('NOT_FOUND'); this.name = 'ServiceNotReadyError'; }
}
export class ParallelDispatchError extends AggregateError {
    partial;
    constructor(errors, partial) { super(errors, '并行分发中的部分监听器失败。'); this.name = 'ParallelDispatchError'; this.partial = Object.freeze([...partial]); }
}
