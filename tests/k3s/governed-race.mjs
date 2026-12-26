async function execute() {
    const {owner,pat}=await authorize();
    const direct=await rawCall(pat,'generic__get_stock_items',{id:input.stock});
    requireOk(direct.status===403 && !direct.headers.get('www-authenticate')?.includes('insufficient_scope'),'pat-hint');
    await step('block',[await order(pat),await stock(pat)]);
    const args={orderId:own,expectedAmount:'10.00'};
    const stale=(await rawCall(pat,checkName,args)).status;
    const blocked=(await rawCall(owner,checkName,args)).status;
    requireOk([401,403].includes(stale) && blocked===403,'block-'+stale+'-'+blocked);
    const names=await list(owner);
    requireOk(!names.includes(checkName) && names.includes(inventory),'filter');
    requireOk((await tool(owner,'generic__count_orders',{})).count===1,'control');
    await step('checked',[await stock(owner)]);
    return {stale,blocked,patHint:false,inventory:true,generic:true};
}
function validateM2(m) {
    requireOk(m.blocked===403 && m.inventory && m.generic,'revocation');
    return 'verified';
}
