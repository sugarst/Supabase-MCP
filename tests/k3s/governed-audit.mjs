async function execute() {
    const {owner,pat}=await authorize();
    await step('inject',[await order(pat),await stock(pat)]);
    // ToolGuard preserves the completed read if the result sink fails.
    const gap=await order(pat);
    await step('reconcile',[gap,await stock(owner)]);
    await step('restored',[await order(pat),await stock(pat)]);
    await closeGrant(owner,pat);
    return {gap,restored:true};
}
function validateM2(m) {
    requireOk(m.restored,'audit');
    return 'verified';
}
