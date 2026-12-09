// A transport failure can happen after commit. Replay the frozen request once.
export async function submitZero(request, send) {
    try {
        return await send(request);
    } catch (error) {
        if (error.status && error.status < 500) throw error;
        return await send(request);
    }
}

export function resolveZeroConflict(error, request) {
    if (error.status !== 409 || error.body?.reason !== 'version-stale') return undefined;
    const current = error.body.current;
    if (!current || !Number.isSafeInteger(current.version) || !Number.isSafeInteger(current.framePtsUs)) return undefined;
    if (current.framePtsUs !== request.framePtsUs) return { kind: 'choose', current };
    return { kind: error.body.sameBasis === true ? 'accept' : 'check-evidence', current };
}
