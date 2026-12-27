import assert from 'node:assert/strict';

// The caller supplies isolated sessions. Only numeric observations and run identifiers leave the fixture.
export async function sample({mode, batch, namespace, users, rounds}, {open, call, close}) {
    assert(['direct', 'read', 'order'].includes(mode));
    assert([batch, namespace].every(value => typeof value === 'string' && value.trim()));
    assert(Number.isSafeInteger(rounds) && rounds >= 4 && rounds <= 6);
    assert(users.length === 2 && users.every(u => u.order) && users[0].order !== users[1].order);
    const order = mode === 'order';
    const selected = order ? users.filter(u => u.pilot === true) : users;
    assert(selected.length > 0);
    const active = [];
    async function measure(index) {
        const {session, user} = active[index % active.length];
        const start = performance.now();
        if (order) {
            const result = await call(session, 'order__check_order', {orderId:user.order, expectedStatus:'paid'});
            assert(result.result === 'match', 'order mismatch');
        } else {
            const rows = await call(session, mode === 'direct' ? 'list_orders' : 'generic__list_orders', {});
            assert(rows.length === 1 && rows[0].id === user.order, 'RLS mismatch');
        }
        // Sub-millisecond calls still occupy one millisecond in the integer report.
        return Math.max(1, Math.ceil(performance.now() - start));
    }
    // Drain peers before teardown even when a worker fails.
    async function wave(count, repeat) {
        const times = [];
        const workers = await Promise.allSettled(Array.from({length:count}, async (_, i) => {
            for (let j = 0; j < repeat; ++j) times.push(await measure(i + j));
        }));
        const failure = workers.find(worker => worker.status === 'rejected');
        if (failure) throw failure.reason;
        return times;
    }
    try {
        for (const user of selected) active.push({user, session:await open(user, mode)});
        const first = await measure(0);
        const report = [];
        for (const c of [1, 4, 8, 16]) {
            await wave(c, 1);
            const times = (await wave(c, rounds)).sort((a, b) => a - b);
            const p = q => times[Math.ceil(times.length * q) - 1];
            report.push({c, n:times.length, p50:p(.5), p95:p(.95), p99:p(.99)});
        }
        return {mode, batch, namespace, first, report};
    } finally {
        const results = await Promise.allSettled(active.map(async entry => close(entry.session)));
        assert(results.every(result => result.status === 'fulfilled'), 'session cleanup failed');
    }
}
