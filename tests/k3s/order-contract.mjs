// Shared by the in-cluster client and offline negative controls.
export async function verifyOrders(assert, call, own, foreign) {
    const both=['amount','status'];
    const match={orderId:own,expectedAmount:'10.00',expectedStatus:'paid'};
    const cases=[
        [match,'match',both,[]],
        [{...match,expectedAmount:'10.01'},'mismatch',both,['amount']],
        [{...match,expectedStatus:'cancelled'},'mismatch',both,['status']],
        [{...match,expectedStatus:'created',expectedAmount:'9.99'},'mismatch',both,both],
        [{orderId:own,expectedAmount:'10'},'match',['amount'],[]],
        [{orderId:own,expectedStatus:'paid'},'match',['status'],[]],
        [{...match,orderId:foreign},'not_found_or_not_visible',[],[]],
        [{...match,orderId:crypto.randomUUID()},'not_found_or_not_visible',[],[]]
    ];
    const traces=new Set();
    for(const [args,result,checked,differences] of cases){
        const value=await call(args);
        assert.deepEqual({result:value.result,checked:value.checked,differences:value.differences},
            {result,checked,differences});
        assert.match(value.traceId,/^[0-9a-f]{32}$/);
        traces.add(value.traceId);
    }
    assert.equal(traces.size,cases.length);
    return [...traces];
}
