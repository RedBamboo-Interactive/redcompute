using RedCompute.App.Services;
using RedCompute.Plugin.OpenCode;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class AcceleratorAdmissionCoordinatorTests
{
    private static readonly AcceleratorWorkload Image = new("cuda:0", "comfyui", "image generation");
    private static readonly AcceleratorWorkload Gemma = new("cuda:0", "ollama", "Gemma inference");

    [Fact]
    public async Task Same_residency_stays_warm_and_transition_releases_once()
    {
        var coordinator = new AcceleratorAdmissionCoordinator();
        var releases = 0;
        using var registration = coordinator.RegisterPreemptibleResident(new(
            "cuda:0", "comfyui", "comfyui:test", _ =>
            {
                Interlocked.Increment(ref releases);
                return Task.FromResult(AcceleratorReleaseResult.Released());
            }));

        await using (await coordinator.AcquireAsync(Image)) { }
        await using (await coordinator.AcquireAsync(Image)) { }
        Assert.Equal(0, releases);

        await using (await coordinator.AcquireAsync(Gemma)) { }
        await using (await coordinator.AcquireAsync(Gemma)) { }
        Assert.Equal(1, releases);
    }

    [Fact]
    public async Task First_language_admission_releases_registered_incompatible_resident()
    {
        var coordinator = new AcceleratorAdmissionCoordinator();
        var releases = 0;
        using var registration = coordinator.RegisterPreemptibleResident(new(
            "cuda:0", "comfyui", "comfyui:test", _ =>
            {
                Interlocked.Increment(ref releases);
                return Task.FromResult(AcceleratorReleaseResult.Released());
            }));

        await using var languageLease = await coordinator.AcquireAsync(Gemma);

        Assert.Equal(1, releases);
    }

    [Fact]
    public async Task Language_waits_for_active_image_before_releasing_it()
    {
        var coordinator = new AcceleratorAdmissionCoordinator();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = coordinator.RegisterPreemptibleResident(new(
            "cuda:0", "comfyui", "comfyui:test", _ =>
            {
                released.TrySetResult();
                return Task.FromResult(AcceleratorReleaseResult.Released());
            }));

        var imageLease = await coordinator.AcquireAsync(Image);
        var languageTask = coordinator.AcquireAsync(Gemma).AsTask();

        await Task.Delay(50);
        Assert.False(languageTask.IsCompleted);
        Assert.False(released.Task.IsCompleted);

        await imageLease.DisposeAsync();
        await using var languageLease = await languageTask;
        Assert.True(released.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Refused_release_does_not_admit_language_or_leak_gate()
    {
        var coordinator = new AcceleratorAdmissionCoordinator();
        var allowRelease = false;
        using var registration = coordinator.RegisterPreemptibleResident(new(
            "cuda:0", "comfyui", "comfyui:test", _ => Task.FromResult(
                allowRelease
                    ? AcceleratorReleaseResult.Released()
                    : AcceleratorReleaseResult.Refused("image backend busy"))));

        await using (await coordinator.AcquireAsync(Image)) { }
        var error = await Assert.ThrowsAsync<AcceleratorAdmissionException>(
            () => coordinator.AcquireAsync(Gemma).AsTask());
        Assert.Contains("busy", error.Message);

        allowRelease = true;
        await using var languageLease = await coordinator.AcquireAsync(Gemma);
    }

    [Fact]
    public async Task Cancelled_waiter_does_not_leak_gate()
    {
        var coordinator = new AcceleratorAdmissionCoordinator();
        var imageLease = await coordinator.AcquireAsync(Image);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.AcquireAsync(Gemma, cts.Token).AsTask());

        await imageLease.DisposeAsync();
        await using var nextImage = await coordinator.AcquireAsync(Image);
    }

    [Fact]
    public async Task Separate_accelerators_are_independent()
    {
        var coordinator = new AcceleratorAdmissionCoordinator();
        var first = await coordinator.AcquireAsync(Image);

        var secondTask = coordinator.AcquireAsync(
            new AcceleratorWorkload("cuda:1", "ollama", "other GPU")).AsTask();
        await using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(1));

        await first.DisposeAsync();
    }

    private static readonly TimeSpan Idle = AcceleratorAdmissionCoordinator.IdleReleaseAfter;
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    /// <summary>A coordinator on a manual clock with one ComfyUI resident; image and music register the same backend.</summary>
    private sealed class IdleFixture : IDisposable
    {
        private readonly IDisposable[] _registrations;
        public ManualClock Clock { get; } = new();
        public List<string> Logs { get; } = [];
        public AcceleratorAdmissionCoordinator Coordinator { get; }
        public int Releases { get; private set; }
        public Func<Task<AcceleratorReleaseResult>> Answer { get; set; } =
            () => Task.FromResult(AcceleratorReleaseResult.Released("freed"));

        public IdleFixture()
        {
            Coordinator = new AcceleratorAdmissionCoordinator(Logs.Add, clock: Clock);
            _registrations = Enumerable.Range(0, 2).Select(_ => Coordinator.RegisterPreemptibleResident(new(
                "cuda:0", "comfyui", "comfyui:test", _ => { Releases++; return Answer(); }))).ToArray();
        }

        public void Dispose() { foreach (var registration in _registrations) registration.Dispose(); }
    }

    [Fact]
    public async Task Idle_accelerator_releases_its_residents_once()
    {
        using var fixture = new IdleFixture();
        await using (await fixture.Coordinator.AcquireAsync(Image)) { }

        fixture.Clock.Advance(Idle - Second);
        Assert.Equal(0, fixture.Releases);
        fixture.Clock.Advance(Second);
        Assert.Equal(1, fixture.Releases);

        fixture.Clock.Advance(Idle * 5);
        Assert.Equal(1, fixture.Releases);

        await using (await fixture.Coordinator.AcquireAsync(Image)) { }
        fixture.Clock.Advance(Idle);
        Assert.Equal(2, fixture.Releases);
    }

    [Fact]
    public void Models_left_loaded_before_a_restart_are_released_without_any_job()
    {
        using var fixture = new IdleFixture();
        fixture.Clock.Advance(Idle);
        Assert.Equal(1, fixture.Releases);
    }

    [Fact]
    public async Task Nothing_is_released_during_a_job_or_right_after_it()
    {
        using var fixture = new IdleFixture();
        var lease = await fixture.Coordinator.AcquireAsync(Image);
        fixture.Clock.Advance(Idle * 3);
        await lease.DisposeAsync();
        fixture.Clock.Advance(Idle - Second);
        Assert.Equal(0, fixture.Releases);

        fixture.Clock.Advance(Second);
        Assert.Equal(1, fixture.Releases);
    }

    [Fact]
    public async Task Every_job_starts_the_idle_wait_again()
    {
        using var fixture = new IdleFixture();
        for (var picture = 0; picture < 5; picture++)
        {
            await using (await fixture.Coordinator.AcquireAsync(Image)) { }
            fixture.Clock.Advance(Idle - Second);
        }

        Assert.Equal(0, fixture.Releases);
    }

    [Fact]
    public async Task A_job_that_arrives_during_an_idle_release_waits_for_it()
    {
        using var fixture = new IdleFixture();
        var answer = new TaskCompletionSource<AcceleratorReleaseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Answer = () => answer.Task;
        fixture.Clock.Advance(Idle);
        Assert.Equal(1, fixture.Releases);

        var job = fixture.Coordinator.AcquireAsync(Image).AsTask();
        Assert.False(job.IsCompleted);

        answer.SetResult(AcceleratorReleaseResult.Released());
        await using var lease = await job.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_idle_release_is_logged_once_and_tried_again_later(bool throws)
    {
        using var fixture = new IdleFixture();
        fixture.Answer = () => throws
            ? throw new HttpRequestException("busy")
            : Task.FromResult(AcceleratorReleaseResult.Refused("busy"));
        fixture.Clock.Advance(Idle);
        fixture.Clock.Advance(Idle);
        Assert.Equal(2, fixture.Releases);
        Assert.Single(fixture.Logs, line => line.Contains("busy"));

        // The gate is free, and once the backend agrees the models go and the retries end.
        await using (await fixture.Coordinator.AcquireAsync(Image)) { }
        fixture.Answer = () => Task.FromResult(AcceleratorReleaseResult.Released());
        fixture.Clock.Advance(Idle);
        fixture.Clock.Advance(Idle);
        Assert.Equal(3, fixture.Releases);
    }

    [Fact]
    public async Task Unregistered_residents_are_left_alone()
    {
        var fixture = new IdleFixture();
        await using (await fixture.Coordinator.AcquireAsync(Image)) { }
        fixture.Dispose();

        fixture.Clock.Advance(Idle * 2);

        Assert.Equal(0, fixture.Releases);
        Assert.Empty(fixture.Logs);
    }

    [Fact]
    public async Task A_provider_that_shuts_down_during_its_idle_release_is_no_refusal()
    {
        var fixture = new IdleFixture();
        fixture.Answer = () =>
        {
            fixture.Dispose();
            return Task.FromResult(AcceleratorReleaseResult.Refused("the client is disposed"));
        };
        fixture.Clock.Advance(Idle);
        fixture.Clock.Advance(Idle * 2);

        Assert.Equal(1, fixture.Releases);
        Assert.Empty(fixture.Logs);
        await using var lease = await fixture.Coordinator.AcquireAsync(Image);
    }

    [Theory]
    [InlineData("ollama/gemma4-heretic-fast", true)]
    [InlineData("OLLAMA/qwen3", true)]
    [InlineData("anthropic/claude-sonnet-4", false)]
    [InlineData("openai/gpt-5", false)]
    [InlineData(null, false)]
    public void Only_Ollama_models_use_local_accelerator_admission(string? model, bool expected)
    {
        Assert.Equal(expected, OpenCodeSessionService.IsLocalAcceleratorModel(model));
    }
}
