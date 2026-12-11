export declare const errorCatalog: {
    readonly DEPENDENCY_CYCLE: {
        readonly code: "DEPENDENCY_CYCLE";
        readonly kind: "protocol";
        readonly status: 400;
        readonly type: "https://kun.zcclaw.cn/problems/protocol/DEPENDENCY_CYCLE";
        readonly owner: "kun.runtime";
        readonly retryable: false;
        readonly title: {
            readonly en: "Dependency cycle";
            readonly "zh-CN": "服务依赖成环";
        };
        readonly message: {
            readonly en: "Service dependencies contain a cycle: {cycle}.";
            readonly "zh-CN": "服务依赖存在环路：{cycle}。";
        };
    };
    readonly DEPENDENCY_MISSING: {
        readonly code: "DEPENDENCY_MISSING";
        readonly kind: "protocol";
        readonly status: 400;
        readonly type: "https://kun.zcclaw.cn/problems/protocol/DEPENDENCY_MISSING";
        readonly owner: "kun.runtime";
        readonly retryable: false;
        readonly title: {
            readonly en: "Missing dependency";
            readonly "zh-CN": "缺少服务依赖";
        };
        readonly message: {
            readonly en: "Entry {entry} requires service key {key}, which has no provider.";
            readonly "zh-CN": "条目 {entry} 请求的服务键 {key} 无人提供。";
        };
    };
    readonly NOT_FOUND: {
        readonly code: "NOT_FOUND";
        readonly kind: "protocol";
        readonly status: 404;
        readonly type: "https://kun.zcclaw.cn/problems/protocol/NOT_FOUND";
        readonly owner: "kun.runtime";
        readonly retryable: false;
        readonly title: {
            readonly en: "Not found";
            readonly "zh-CN": "资源不存在";
        };
        readonly message: {
            readonly en: "The requested resource does not exist or is not visible to the caller.";
            readonly "zh-CN": "请求的资源不存在或对当前调用者不可见。";
        };
    };
    readonly REGISTRATION_CONFLICT: {
        readonly code: "REGISTRATION_CONFLICT";
        readonly kind: "business";
        readonly status: 409;
        readonly type: "https://kun.zcclaw.cn/problems/business/REGISTRATION_CONFLICT";
        readonly owner: "kun.runtime";
        readonly retryable: false;
        readonly title: {
            readonly en: "Registration conflict";
            readonly "zh-CN": "注册冲突";
        };
        readonly message: {
            readonly en: "Registration {key} is already owned by entry {owner}.";
            readonly "zh-CN": "注册 {key} 已由条目 {owner} 占用。";
        };
    };
};
