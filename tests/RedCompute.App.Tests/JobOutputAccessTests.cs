using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using RedCompute.Core.Jobs;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class JobOutputAccessTests
{
    [Theory]
    [InlineData("owner", HttpStatusCode.OK)]
    [InlineData("other-user", HttpStatusCode.NotFound)]
    public async Task Confidential_output_uses_job_read_permissions(string reader, HttpStatusCode expected)
    {
        await using var host = await GenerateHarness.StartAsync((app, _, _, _) =>
            app.Use(async (context, next) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", reader)], "test"));
                await next();
            }));

        var provenance = JobProvenance.DirectRedCompute("POST", "/image-gen/generate",
            new JobBeneficiary("user", "owner", "Owner"), null, null);
        var job = host.Jobs.CreateJob(new JobSubmission("image-gen", host.Scripted.Name, "{}", provenance,
            Confidential: true));
        byte[] bytes = [11, 22, 33];
        var path = Path.Combine(host.Folder, "sample.bin");
        await File.WriteAllBytesAsync(path, bytes);
        host.Jobs.MarkCompleted(job.Id, path, bytes.Length, "application/octet-stream", """{"test":true}""");

        using var response = await host.Client.GetAsync($"/image-gen/jobs/{job.Id}/output");
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK)
        {
            Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
            return;
        }

        Assert.False(response.Headers.Contains("X-Result-Json"));
        using var missing = await host.Client.GetAsync($"/image-gen/jobs/{Guid.NewGuid()}/output");
        Assert.Equal(missing.StatusCode, response.StatusCode);
        Assert.Equal(await missing.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync());
    }
}
