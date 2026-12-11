export function defineEvent(name, mode, terminal) {
    if (!name.trim() || !['emit', 'waterfall', 'parallel', 'serial', 'bail'].includes(mode))
        throw new TypeError('事件名称或分发模式无效。');
    return Object.freeze({ name, mode, ...(terminal ? { terminal } : {}) });
}
