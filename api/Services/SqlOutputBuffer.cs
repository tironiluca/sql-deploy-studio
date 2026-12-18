namespace SqlDeploy.Api.Services;

internal sealed class SqlOutputBuffer(IConfiguration? configuration)
{
    private readonly int maxRows=Math.Clamp(configuration?.GetValue("Deployment:MaxOutputRowsPerStep",1000)??1000,1,10000);
    private readonly int maxCharacters=Math.Clamp(configuration?.GetValue("Deployment:MaxOutputCharactersPerStep",65536)??65536,1024,1048576);
    private readonly List<string> lines=[];
    private int characters,rows;
    public bool Truncated {get;private set;}
    public bool CanCaptureRow=>rows<maxRows && characters<maxCharacters;
    public int Count {get{lock(lines)return lines.Count;}}
    public List<string> Snapshot(int start=0){lock(lines)return lines.Skip(start).ToList();}
    public void Row(string value){rows++;Add(value);}
    public void Omitted(){lock(lines)Truncated=true;}
    public void Add(string value)
    {
        lock(lines){
            if(characters>=maxCharacters || lines.Count>=2000){Truncated=true;return;}
            var limit=Math.Min(4096,maxCharacters-characters);
            if(value.Length>limit){value=value[..limit]+" [truncated]";Truncated=true;}
            lines.Add(value);characters+=value.Length;
        }
    }
    public List<string> Finish(string? truncationMessage = null)
    {
        var result=Snapshot();
        if(Truncated)result.Add(truncationMessage ?? "SQL output truncated by configured row, line, or character limits. Execution and migration receipts are unaffected.");
        return result;
    }
}
