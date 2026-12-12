namespace RedCompute.App.Services.Jobs;

internal sealed class InlineMusicInputException()
    : ArgumentException("Music source audio must be stored in Leaf before the job is written");
