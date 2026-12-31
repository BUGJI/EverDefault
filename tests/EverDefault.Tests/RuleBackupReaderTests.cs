using System;
using System.Collections.Generic;
using System.IO;
using EverDefault.App.Services;
using EverDefault.Core.Model;
using Newtonsoft.Json;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class RuleBackupReaderTests
    {
        private const string CustomRule =
            @"'Kind':'CustomRegistry','Action':'LogOnly','KeyPatterns':['HKCU\\Software\\Example']";

        [Theory]
        [InlineData("'Enabled':'true'")]
        [InlineData("'Enabled':1")]
        [InlineData("'Enabled':null")]
        [InlineData("'ManageOpenWith':'false'")]
        [InlineData("'ManageOpenWith':0")]
        [InlineData("'ManageFileAssociation':'true'")]
        [InlineData("'ManageFileAssociation':1")]
        [InlineData("'RefreshShell':'true'")]
        [InlineData("'RefreshShell':1")]
        [InlineData("'IntervalSeconds':'30'")]
        [InlineData("'IntervalSeconds':1.5")]
        [InlineData("'IntervalSeconds':true")]
        [InlineData("'IntervalSeconds':null")]
        [InlineData("'Priority':'1'")]
        [InlineData("'Priority':1.5")]
        [InlineData("'Priority':true")]
        [InlineData("'Priority':null")]
        public void RejectsNonBooleanAndNonIntegerTokensBeforeMapping(string field)
        {
            AssertRuleRejected("{" + CustomRule + "," + field + "}", "第 1 条规则无效");
        }

        [Fact]
        public void AcceptsCaseInsensitiveFieldNamesAndNullableBooleans()
        {
            var rules = ReadRule(
                "{'kind':'CustomRegistry','action':'LogOnly','keypatterns':['HKCU\\\\Software\\\\Example']," +
                "'enabled':false,'priority':5,'intervalseconds':30," +
                "'manageopenwith':null,'managefileassociation':null,'refreshshell':null}");

            var rule = Assert.Single(rules);
            Assert.False(rule.Enabled);
            Assert.Equal(5, rule.Priority);
            Assert.Equal(30, rule.IntervalSeconds);
        }

        [Fact]
        public void AcceptsBooleanValuesAndMapsDefaultAppFlags()
        {
            var rules = ReadRule(
                "{'Kind':'DefaultApp','Extensions':['.pdf'],'ProgId':'Viewer'," +
                "'ManageOpenWith':false,'ManageFileAssociation':true}");

            var rule = Assert.IsType<DefaultAppRule>(Assert.Single(rules));
            Assert.False(rule.ManageOpenWith);
            Assert.True(rule.ManageFileAssociation);
        }

        [Theory]
        [InlineData("{'Kind':'CustomRegistry','Action':'LogOnly','KeyPatterns':['HKCU\\\\Software\\\\Example'],'$type':'x'}")]
        [InlineData("{'Kind':'DefaultApp','Extensions':['.pdf'],'ProgId':'Viewer','$id':'x'}")]
        [InlineData("{'Kind':'DefaultApp','Extensions':['.pdf'],'ProgId':'Viewer','ProgIdMap':{'.pdf':'Viewer','$type':'x'}}")]
        public void RejectsMetadataPropertiesInRuleAndProgIdMap(string rule)
        {
            AssertRuleRejected(rule, "第 1 条规则无效");
        }

        [Fact]
        public void AllowsMetadataNamedFieldsInsideSkippedUnknownObjects()
        {
            var rules = ReadDocument("{\"Version\":1,\"Rules\":[],\"Extra\":{\"$type\":\"ignored\",\"nested\":{\"$id\":1}}}");

            Assert.Empty(rules);
        }

        [Fact]
        public void RejectsDuplicateRuleFieldsIgnoringCase()
        {
            var rule = "{'Kind':'DefaultApp','Extensions':['.pdf'],'ProgId':'One','progid':'Two'}";
            AssertRuleRejected(rule, "第 1 条规则无效");
        }

        [Fact]
        public void RejectsDocumentNestedBeyondDepthLimit()
        {
            var nested = new string('[', 40) + new string(']', 40);
            var document = "{\"Version\":1,\"Rules\":[],\"Extra\":" + nested + "}";
            using (var temp = new TempDirectory())
            {
                var path = temp.File("deep.json");
                File.WriteAllText(path, document);
                Assert.ThrowsAny<JsonException>(() => RuleBackupFile.Read(path));
            }
        }

        [Fact]
        public void AcceptsDocumentAtDepthLimit()
        {
            // Root object, Extra object, then 30 arrays stays within the limit of 32.
            var nested = new string('[', 30) + new string(']', 30);
            var rules = ReadDocument("{\"Version\":1,\"Rules\":[],\"Extra\":{\"value\":" + nested + "}}");

            Assert.Empty(rules);
        }

        [Fact]
        public void RejectsDuplicateProgIdMapKeysAfterNormalizationCaseInsensitively()
        {
            var rule = "{'Kind':'DefaultApp','Extensions':['.pdf'],'ProgId':'Viewer'," +
                "'ProgIdMap':{'.pdf':'One',' PDF ':'Two'}}";
            AssertRuleRejected(rule, "第 1 条规则无效");
        }

        private static List<RuleBase> ReadRule(string rule)
        {
            return ReadDocument("{'Rules':[" + rule + "]}");
        }

        private static List<RuleBase> ReadDocument(string document)
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("doc.json");
                File.WriteAllText(path, document);
                return RuleBackupFile.Read(path);
            }
        }

        private static void AssertRuleRejected(string rule, string message)
        {
            var error = Assert.Throws<InvalidDataException>(() => ReadRule(rule));
            Assert.Contains(message, error.Message);
        }
    }
}
