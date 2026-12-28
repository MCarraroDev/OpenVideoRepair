using VideoRepair.Engine;

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // let the engine stop cleanly and discard its incomplete output
    cancel.Cancel();
};
return new RepairEngine().Run(args, Console.WriteLine, cancellationToken: cancel.Token);
