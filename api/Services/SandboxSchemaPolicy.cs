using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlDeploy.Api.Services;

internal static class SandboxSchemaPolicy
{
    // A sandbox's modules must not lead callers back to unmasked databases,
    // files or remote providers. Unsupported/dynamic references fail closed.
    internal static void Validate(IEnumerable<string> statements,bool hasSynonyms) {
        if(hasSynonyms)throw new InvalidOperationException("Sandbox sources with synonyms are unsupported; remove or independently review those references in a separate sanitized source.");
        foreach(var sql in statements) {
            if(string.IsNullOrWhiteSpace(sql))throw new InvalidOperationException("Sandbox source contains a schema object whose definition is unavailable.");
            var fragment=new TSql160Parser(true).Parse(new StringReader(sql),out var errors);
            if(errors.Count!=0)throw new InvalidOperationException("Sandbox schema contains SQL outside the supported parser coverage.");
            var visitor=new References();fragment.Accept(visitor);
            if(visitor.External)throw new InvalidOperationException("Sandbox schema contains cross-database, dynamic execution or external data references. Use an independently sanitized source.");
        }
    }
    private sealed class References:TSqlFragmentVisitor {
        internal bool External;
        public override void Visit(SchemaObjectName node){if(node.Identifiers.Count>2)External=true;}
        public override void Visit(ExecuteStatement node)=>External=true;
        public override void Visit(UseStatement node)=>External=true;
        public override void Visit(AdHocDataSource node)=>External=true;
        public override void Visit(OpenRowsetTableReference node)=>External=true;
        public override void Visit(InternalOpenRowset node)=>External=true;
        public override void Visit(OpenRowsetCosmos node)=>External=true;
        public override void Visit(BulkOpenRowset node)=>External=true;
        public override void Visit(OpenQueryTableReference node)=>External=true;
        public override void Visit(AdHocTableReference node)=>External=true;
    }
}
