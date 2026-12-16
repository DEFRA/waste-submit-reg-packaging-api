using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using NSubstitute;
using WasteSubmitRegPackaging.Packaging.Domain;
using WasteSubmitRegPackaging.Packaging.Infrastructure;

namespace WasteSubmitRegPackagingApi.Test.UnitTests.Packaging;

public sealed class PackagingFileValidatorTest
{
    // Written out, not taken from the validator, so a change to its list fails here.
    private const string Header =
        "organisation_id,subsidiary_id,organisation_size,submission_period,packaging_activity,packaging_type," +
        "packaging_class,packaging_material,packaging_material_subtype,from_country,to_country," +
        "packaging_material_weight,packaging_material_units,transitional_packaging_units,ram_rag_rating";

    private const string Row = "110001,,L,2025-H1,SO,HH,P1,PL,Rigid,,,458,,,G";

    public static TheoryData<string> MatchingFiles => new()
    {
        $"{Header}\n{Row}\n",
        $"{Header}\r\n{Row}\r\n",
        Header,
        $"﻿{Header}\n{Row}\n",
        $"\"{Header.Replace(",", "\",\"")}\"\n{Row}\n"
    };

    public static TheoryData<string> OtherFiles => new()
    {
        "",
        $"{Row}\n",
        $"\n{Header}\n",
        $"{Header.Replace(",ram_rag_rating", "")}\n{Row}\n",
        $"{Header},another_column\n{Row}\n",
        $"{Header.Replace("organisation_id,subsidiary_id", "subsidiary_id,organisation_id")}\n{Row}\n",
        $"{Header.Replace("packaging_type", "packaging_kind")}\n{Row}\n",
        new string('x', 10_000)
    };

    [Theory]
    [MemberData(nameof(MatchingFiles))]
    public async Task A_file_whose_first_line_has_the_required_columns_passes(string content) =>
        Assert.Equal(PackagingFileCheck.Passed, await CheckAsync(content));

    [Theory]
    [MemberData(nameof(OtherFiles))]
    public async Task A_file_whose_first_line_is_anything_else_has_one_error(string content) =>
        Assert.Equal(new PackagingFileCheck(ErrorCount: 1, WarningCount: 0), await CheckAsync(content));

    private static Task<PackagingFileCheck> CheckAsync(string content)
    {
        var s3 = Substitute.For<IAmazonS3>();
        s3.GetObjectAsync("bucket", "key", Arg.Any<CancellationToken>())
            .Returns(new GetObjectResponse { ResponseStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });

        return new PackagingFileValidator(s3).CheckAsync(
            new StoredFile("packaging.csv", "bucket", "key"), TestContext.Current.CancellationToken);
    }
}
