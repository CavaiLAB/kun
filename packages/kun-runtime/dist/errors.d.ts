import { errorCatalog } from './error-catalog.js';
export interface RuntimeErrorDetail {
    type: string;
    title: string;
    status: number;
    code: string;
    message: string;
    detail: string;
    trace_id: string;
    pointer?: string;
}
/** 使用冻结目录中的错误码，过滤与不存在共用 NOT_FOUND。 */
export declare class RuntimeError extends Error {
    readonly code: keyof typeof errorCatalog;
    readonly pointer?: string | undefined;
    readonly args: Readonly<Record<string, string>>;
    constructor(code: keyof typeof errorCatalog, args?: Record<string, string>, pointer?: string | undefined);
    toDetail(traceId?: string, language?: 'zh-CN' | 'en'): RuntimeErrorDetail;
}
export declare class ServiceNotReadyError extends RuntimeError {
    constructor();
}
export declare class ParallelDispatchError<T = unknown> extends AggregateError {
    readonly partial: readonly T[];
    constructor(errors: unknown[], partial: T[]);
}
