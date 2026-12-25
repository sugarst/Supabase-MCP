const inventory = 'inventory__check_stock';
const selection = [inventory,checkName].sort();
const body = {itemId:input.stock,quantity:2};
const preview = async owner => success(await api(owner,'capabilities',undefined,'GET'),200,'preview');
const issue = (owner,p) => api(owner,'tokens',{name:'business-only',tools:p.tools.filter(t=>selection.includes(t.name)),
    releaseDigest:p.releaseDigest,ttlDays:7},'POST',randomUUID());
const list = async user => (await rpc(user,'tools/list')).tools.map(t=>t.name).sort();
async function stock(user) {
    const result = await tool(user,inventory,body);
    requireOk(result.result==='sufficient' && Object.keys(result).sort().join()==='result,traceId','stock');
    return result.traceId;
}
async function order(user) {
    const result = await tool(user,checkName,{orderId:own,expectedAmount:'10.00'});
    requireOk(result.result==='match','order');
    return result.traceId;
}
async function denied(user) {
    for (const [name,args] of [['generic__get_stock_items',{id:input.stock}],['generic__export_stock_items_csv',{}],
        ['generic__get_orders',{id:own}],['generic__export_orders_csv',{}]])
    {
        const status=(await rawCall(user,name,args)).status;
        requireOk(status===403,'denied-'+name.replaceAll('_','-')+'-'+status);
    }
}
async function authorize() {
    const owner={token:(await login(desktop,'employee-a','order.check inventory.check inventory.read')).access_token};
    await start(owner,userA);
    const p=await preview(owner);
    requireOk(p.tools.length===12 && p.releaseDigest===input.policy,'preview-'+p.tools.length);
    requireOk((await list(owner)).includes(inventory),'desktop-scope');
    await consent(owner,12);
    const pat=await success(await issue(owner,p),201,'mint');
    requireOk((await open(pat)).join()===selection.join(),'selection');
    return {owner,pat,p};
}
async function closeGrant(owner,pat) {
    await success(await api(owner,'authorization',undefined,'DELETE'),204,'revoke');
    requireOk((await rawCall(pat)).status===401,'revocation');
}

async function execute() {
    const restricted={token:(await login(desktop,'employee-a','order.check inventory.check')).access_token};
    await start(restricted,userA);
    const available=await list(restricted);
    requireOk(!available.includes(inventory) && !available.includes('generic__get_stock_items'),'missing-read');
    requireOk((await rawCall(restricted,inventory,body)).status===403,'missing-read-call');
    requireOk((await send(restricted,'/link',undefined,'DELETE')).status===204,'unlink');
    const {owner,pat}=await authorize();
    const checked=[await order(owner),await order(pat),await stock(owner),await stock(pat)];
    await denied(pat);
    await step('access',checked);
    await closeGrant(owner,pat);
    return {desktop:true,pat:true,unselectedDenied:4,missingRead:403};
}

function validateM2(m) {
    requireOk(m.desktop && m.pat && m.unselectedDenied===4 && m.missingRead===403,'access');
    return 'verified';
}
