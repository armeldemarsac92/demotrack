using Demotrack.Canonical;
using Demotrack.Canonical.Knowledge;
using Demotrack.Ingestion;
using Xunit;

namespace Demotrack.Tests;

public sealed class DatedAppointmentRuleTests
{
    private const string ArticleId = "JORFARTI000000000001";
    private const string ArticleLocator = "jorf/global/" + ArticleId + ".xml :: /ARTICLE/BLOC_TEXTUEL/CONTENU, ";
    private const string CabinetTextId = "JORFTEXT000000000001";
    private const string CabinetVersionPath = "jorf/global/texte/version/JORF/TEXT/00/00/00/00/00/" + CabinetTextId + ".xml";
    private const string CabinetArticleLocator = "jorf/global/article/JORF/ARTI/00/00/00/00/00/" + ArticleId +
        ".xml :: /ARTICLE/BLOC_TEXTUEL/CONTENU, ";
    private const string CabinetAuthority = "ministre délégué auprès du ministre de la cohésion, chargé de l’aménagement";
    private const string CabinetRole = "Conseillère affaires européennes et prévention des inondations";
    private const string Heading = "Sont nommés membres du Gouvernement et participent au conseil des ministres pour les affaires relevant de leurs attributions :";
    private const string Delegation = "Elle est déléguée auprès de la ministre de la transition écologique ;";
    private static readonly DateOnly Signature = new(2019, 9, 3);

    [Fact]
    public void CorroboratesTheFullDelegatedOfficeAtTheSignatureOfASilentAct()
    {
        var nomination = GovernmentNomination();

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.Null(nomination.EffectiveOn);
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { GovernmentActSilent = false }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ClaimedStart = Signature.AddDays(1) }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { EffectiveOn = Signature }));
    }

    [Fact]
    public void UsesTheExplicitEffectiveDateInsteadOfTheSignature()
    {
        var effective = Signature.AddDays(2);
        var nomination = GovernmentNomination() with
        {
            Excerpt = "Mme Camille ROBIN, haute-commissaire à la prévention des inondations, à compter du 5 septembre 2019. " + Delegation,
            ClaimedStart = effective,
            EffectiveOn = effective,
            GovernmentActSilent = false
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ClaimedStart = Signature }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { EffectiveOn = effective.AddDays(1) }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedStart = Signature, EffectiveOn = null, GovernmentActSilent = true
        }));
    }

    [Fact]
    public void RequiresTheFullOfficeIndependentMinistryAndExactName()
    {
        var nomination = GovernmentNomination();

        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ClaimedOrganization = "ministre des armées" }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedRole = nomination.ClaimedRole + " et des transports"
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ClaimantName = "Camille ROBINNE" }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimantName = "Camille PERRIN", SubjectName = "Camille PERRIN"
        }));
    }

    [Fact]
    public void RequiresTheOriginalGovernmentTitleAndSameArticleContext()
    {
        var nomination = GovernmentNomination();

        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Title = "Décret du 2 septembre 2019 relatif à la composition du Gouvernement"
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ContextLocator = nomination.ContextLocator!.Replace(ArticleId, "JORFARTI000000000002", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ContextExcerpt = null }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ObservedOn = nomination.ClaimedEnd.AddDays(-1) }));
    }

    [Fact]
    public void RequiresAnExplicitEffectiveDateForOtherOffices()
    {
        var nomination = InstitutionalNomination();

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Excerpt = "Mme Camille Robin est nommée directrice générale des études."
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ClaimedStart = nomination.ClaimedEnd }));
    }

    [Fact]
    public void RecordsRejectionsOnlyForNominationsThatLackCorroborationFromEitherPath()
    {
        var supported = InstitutionalNomination();
        var citationWithoutEffectiveDate = new NominalDocumentCandidate(
            supported.ClaimantId, supported.SubjectId, supported.ClaimObservationId, supported.DecisionObservationId,
            ArticleId, supported.ClaimantName, supported.SubjectName, supported.ClaimedRole, supported.ClaimedOrganization,
            supported.ObservedOn, "nomination", supported.Excerpt, supported.PublishedOn, EffectiveOn: null);
        var otherCitation = citationWithoutEffectiveDate with { DecisionObservationId = 3 };
        var wrongAssignment = supported with
        {
            DecisionObservationId = 4,
            Excerpt = "Mme Camille Robin est nommée directrice générale des archives, à compter du 8 janvier 2025."
        };
        var cessation = supported with
        {
            DecisionObservationId = 5, DecisionKind = "fin_fonctions", EffectiveOn = supported.ClaimedEnd
        };

        var result = NominalIdentityResolution.Evaluate([citationWithoutEffectiveDate, otherCitation],
            [supported, wrongAssignment, cessation]);

        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(supported.DecisionObservationId, candidate.DecisionObservationId);
        Assert.Null(candidate.ContradictionObservationId);
        Assert.Collection(result.Rejections.OrderBy(rejection => rejection.DecisionObservationId),
            rejection => Assert.Equal((3L, "document_reference", "missing_effective_date"),
                (rejection.DecisionObservationId, rejection.EvidenceBasis, rejection.Reason)),
            rejection => Assert.Equal((4L, "independent_appointment", "uncorroborated_appointment"),
                (rejection.DecisionObservationId, rejection.EvidenceBasis, rejection.Reason)));
    }

    [Theory]
    [InlineData("alors", true)]
    [InlineData("lorsqu'il était", true)]
    [InlineData("lorsqu’elle était", false)]
    public void CorroboratesACollectiveAppointmentFromTheNamedCabinetAndExplicitDate(
        string tenureFormulation, bool corroborates)
    {
        var nomination = CabinetNomination();
        nomination = nomination with
        {
            ClaimedRole = nomination.ClaimedRole.Replace("alors", tenureFormulation, StringComparison.Ordinal),
            ClaimedOrganization = nomination.ClaimedOrganization.Replace("alors", tenureFormulation, StringComparison.Ordinal)
        };

        Assert.Equal(corroborates, DatedAppointmentRule.Corroborates(nomination));
        Assert.Equal(corroborates, DatedAppointmentRule.Corroborates(nomination with { ClaimedRole = CabinetRole }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedRole = "Conseillère affaires européennes au sein du " + nomination.ClaimedOrganization
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimantName = "Camille Perrin", SubjectName = "Camille Perrin"
        }));
    }

    [Fact]
    public void RequiresTheSameNamedSignatoryAndFullPortfolioInTheIndependentClaim()
    {
        var nomination = CabinetNomination() with { ClaimedRole = CabinetRole };

        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            SignatureExcerpt = nomination.SignatureExcerpt!.Replace("Jules Perrin", "Julien Perrin", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = "cabinet du ministre délégué chargé de l’aménagement"
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = nomination.ClaimedOrganization + " et des transports"
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            AuthorityExcerpt = nomination.AuthorityExcerpt!.Replace("de la cohésion", "des transports", StringComparison.Ordinal)
        }));
    }

    [Theory]
    [InlineData("cabinet du ")]
    [InlineData("cabinet de Monsieur Jules Perrin, alors ")]
    public void CorroboratesTheSamePairedPortfolioWithOrWithoutTheRepeatedArticle(string cabinet)
    {
        const string signedAuthority = "ministre délégué auprès du ministre de la cohésion, chargé de la coordination entre les régions et les départements";
        const string claimedAuthority = "ministre délégué auprès du ministre de la cohésion, chargé de la coordination entre les régions et départements";
        var nomination = CabinetNomination();
        nomination = nomination with
        {
            ClaimedRole = CabinetRole,
            ClaimedOrganization = cabinet + claimedAuthority,
            Title = nomination.Title.Replace(CabinetAuthority, signedAuthority, StringComparison.Ordinal),
            ContextExcerpt = nomination.ContextExcerpt!.Replace(CabinetAuthority, signedAuthority, StringComparison.Ordinal),
            AuthorityExcerpt = nomination.AuthorityExcerpt!.Replace(CabinetAuthority, signedAuthority, StringComparison.Ordinal)
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = cabinet + claimedAuthority.Replace("départements", "communes", StringComparison.Ordinal)
        }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOptionalPortfolioArticleCannotMaskAnEarlierCessation(bool qualifiedRole)
    {
        const string signedCabinet = "cabinet du ministre chargé de la coordination entre les régions et les départements";
        const string claimedCabinet = "cabinet du ministre chargé de la coordination entre les régions et départements";
        var cessation = CabinetNomination() with
        {
            ClaimedRole = qualifiedRole ? CabinetRole + " au " + claimedCabinet : CabinetRole,
            ClaimedOrganization = claimedCabinet,
            DecisionKind = "fin_fonctions",
            EffectiveOn = new DateOnly(2025, 1, 15),
            Excerpt = $"Il est mis fin aux fonctions de Mme Camille ROBIN en qualité de {CabinetRole} au {signedCabinet}, à compter du 15 janvier 2025."
        };

        Assert.True(DatedAppointmentRule.Contradicts(cessation));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with
        {
            Excerpt = cessation.Excerpt.Replace("départements", "communes", StringComparison.Ordinal)
        }));
    }

    [Theory]
    [InlineData("directeur de cabinet, à compter du 8 janvier 2025", "")]
    [InlineData("directeur du cabinet", ", à compter du 8 janvier 2025")]
    public void CorroboratesTheNamedCabinetDirectorUsingTheExactAppointmentDate(string member, string headingDate)
    {
        const string organization = "cabinet de Monsieur Jules Perrin, alors " + CabinetAuthority;
        var nomination = CabinetNomination() with
        {
            ClaimedRole = "Directeur du " + organization,
            ClaimedOrganization = organization,
            Excerpt = "M. Camille ROBIN, " + member + " ;",
            ContextExcerpt = $"Sont nommés au cabinet du {CabinetAuthority}{headingDate} :"
        };

        Assert.NotNull(JorfConnector.ReadCollectiveCabinetAppointment(nomination.ContextExcerpt, nomination.Excerpt));
        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedRole = "Directeur adjoint du " + organization
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedRole = nomination.ClaimedRole.Replace("Jules Perrin", "Julien Perrin", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedStart = nomination.ClaimedStart.AddDays(1),
            EffectiveOn = nomination.ClaimedStart.AddDays(1)
        }));
    }

    [Theory]
    [InlineData("chef adjoint", "M.")]
    [InlineData("cheffe adjointe", "Mme")]
    public void CorroboratesADeputyChiefOfCabinetWithTheSameSignatory(string role, string honorific)
    {
        const string organization = "cabinet de Monsieur Jules Perrin, alors " + CabinetAuthority;
        var nomination = CabinetNomination() with
        {
            ClaimedOrganization = organization,
            ClaimedRole = role + " du " + organization,
            Excerpt = $"{honorific} Camille ROBIN, {role} de cabinet, à compter du 8 janvier 2025."
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ClaimedRole = "chef du " + organization }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { SignatureExcerpt = null }));
    }

    [Fact]
    public void RequiresMatchingSignedEvidenceForTheCabinetOfASecretaryOfState()
    {
        const string authority = "secrétaire d’État auprès du ministre de la cohésion, chargée de l’aménagement";
        var nomination = CabinetNomination() with
        {
            ClaimedRole = CabinetRole,
            ClaimedOrganization = $"cabinet de la {authority}",
            Title = $"Arrêté du 1er janvier 2025 portant nomination au cabinet de la {authority}",
            Excerpt = $"Mme Camille ROBIN est nommée {CabinetRole.ToLowerInvariant()} au cabinet de la {authority}, à compter du 8 janvier 2025.",
            Locator = CabinetArticleLocator + $"segment 1 ({ArticleId})",
            ContextExcerpt = null,
            ContextLocator = null,
            AuthorityExcerpt = $"La {authority},"
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { SignatureExcerpt = null }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            AuthorityExcerpt = nomination.AuthorityExcerpt!.Replace("de la cohésion", "des transports", StringComparison.Ordinal)
        }));
    }

    [Fact]
    public void RequiresTheDirectSignatureForAnIndividualAppointmentInAMixedAct()
    {
        const string authority = "ministre des transports";
        var nomination = CabinetNomination() with
        {
            ClaimedRole = CabinetRole,
            ClaimedOrganization = $"cabinet de la {authority}",
            Title = $"Arrêté du 1er janvier 2025 portant cessation de fonctions et nomination au cabinet de la {authority}",
            Excerpt = $"Mme Camille ROBIN est nommée {CabinetRole.ToLowerInvariant()} au cabinet de la {authority}, à compter du 8 janvier 2025.",
            Locator = CabinetArticleLocator + $"segment 1 ({ArticleId})",
            ContextExcerpt = null,
            ContextLocator = null,
            AuthorityExcerpt = $"La {authority},"
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { SignatureExcerpt = null }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { AuthorityExcerpt = "La ministre de la cohésion," }));
    }

    [Fact]
    public void CorroboratesAnIndividualCabinetAppointmentUsingItsArticleAndSignatory()
    {
        var nomination = CabinetNomination() with
        {
            Excerpt = $"Mme Camille ROBIN est nommée {CabinetRole.ToLowerInvariant()} au cabinet du {CabinetAuthority}, à compter du 8 janvier 2025.",
            Locator = CabinetArticleLocator + $"segment 1 ({ArticleId})",
            ContextExcerpt = null,
            ContextLocator = null
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { SignatureExcerpt = null }));
        var fullOrganization = $"cabinet de Monsieur Jules Perrin, alors {CabinetAuthority}";
        Assert.True(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = fullOrganization,
            ClaimedRole = CabinetRole + " au sein du " + fullOrganization
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = fullOrganization.Replace("de la cohésion", "des transports", StringComparison.Ordinal),
            ClaimedRole = CabinetRole
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Excerpt = nomination.Excerpt.Replace("de la cohésion", "des transports", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Locator = nomination.Locator.Replace("segment 1", "segments 1–2", StringComparison.Ordinal)
        }));
    }

    [Theory]
    [InlineData("chef", "M.")]
    [InlineData("cheffe", "Mme")]
    public void CorroboratesAChiefOfTheSameNamedCabinet(string role, string honorific)
    {
        const string organization = "cabinet de Monsieur Jules Perrin, alors " + CabinetAuthority;
        var nomination = CabinetNomination() with
        {
            ClaimedOrganization = organization,
            ClaimedRole = role + " de " + organization,
            Excerpt = $"{honorific} Camille ROBIN, {role} de cabinet, à compter du 8 janvier 2025."
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedRole = nomination.ClaimedRole.Replace("Jules Perrin", "Julien Perrin", StringComparison.Ordinal)
        }));
        const string officialCabinet = "cabinet du " + CabinetAuthority;
        Assert.True(DatedAppointmentRule.Contradicts(nomination with
        {
            ClaimedRole = role + " de " + officialCabinet,
            ClaimedOrganization = officialCabinet,
            DecisionKind = "fin_fonctions",
            Excerpt = $"Il est mis fin aux fonctions de {honorific} Camille ROBIN, {role} de cabinet au {officialCabinet}, à compter du 15 janvier 2025.",
            EffectiveOn = new DateOnly(2025, 1, 15)
        }));
    }

    [Fact]
    public void CorroboratesTwoWordingsForTheSameChiefOfCabinetRemit()
    {
        var nomination = CabinetNomination() with
        {
            ClaimedRole = "chef de cabinet chargé des relations institutionnelles",
            Excerpt = "M. Camille ROBIN, chef de cabinet en charge des relations institutionnelles, à compter du 8 janvier 2025."
        };

        Assert.Null(DatedAppointmentRule.RejectionReason(nomination, out var usesCabinetSignature));
        Assert.True(usesCabinetSignature);

        var unresolved = nomination with
        {
            ClaimedRole = "chef de cabinet chargé des relations territoriales"
        };
        Assert.Equal(AppointmentRejectionReason.UnresolvedCabinetRole,
            DatedAppointmentRule.RejectionReason(unresolved, out usesCabinetSignature));
        Assert.False(usesCabinetSignature);
        Assert.Equal(AppointmentRejectionReason.UnverifiedSignedCabinetAppointment,
            DatedAppointmentRule.RejectionReason(unresolved with { SignatureLocator = null }, out usesCabinetSignature));
        Assert.False(usesCabinetSignature);

        const string organization = "cabinet du ministre délégué chargé de l’aménagement";
        var cessation = nomination with
        {
            ClaimedOrganization = organization,
            ClaimedRole = "chef de cabinet chargé des relations institutionnelles au sein du " + organization,
            DecisionKind = "fin_fonctions",
            Excerpt = $"Il est mis fin aux fonctions de M. Camille ROBIN, chef de cabinet en charge des relations institutionnelles au {organization}, à compter du 15 janvier 2025.",
            EffectiveOn = new DateOnly(2025, 1, 15)
        };
        Assert.True(DatedAppointmentRule.Contradicts(cessation));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with
        {
            Excerpt = cessation.Excerpt.Replace("des relations institutionnelles", "des relations territoriales", StringComparison.Ordinal)
        }));
    }

    [Theory]
    [InlineData("conseiller technique chargé de la médiation", "conseiller technique en charge de la médiation", false)]
    [InlineData("conseillère spéciale en charge d’un programme de prévention", "conseillère spéciale chargée d’un programme de prévention", true)]
    public void CorroboratesEquivalentChargeWordingForTheSameSignedCabinetRole(
        string claimedRole, string officialRole, bool qualifiedRole)
    {
        var nomination = CabinetNomination();
        nomination = nomination with
        {
            ClaimedRole = qualifiedRole ? claimedRole + " au sein du " + nomination.ClaimedOrganization : claimedRole,
            Excerpt = $"Mme Camille ROBIN, {officialRole}, à compter du 8 janvier 2025."
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { SignatureLocator = null }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedRole = claimedRole + " au sein du cabinet du ministre des transports"
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Excerpt = $"Mme Camille ROBIN, {officialRole} et directrice de cabinet, à compter du 8 janvier 2025."
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Excerpt = $"Mme Camille ROBIN, {officialRole} jusqu’au 16 janvier 2025, à compter du 8 janvier 2025."
        }));
    }

    [Theory]
    [InlineData("conseiller spécial chargé de la médiation")]
    [InlineData("conseiller technique chargé de la prévention")]
    [InlineData("conseiller technique chargé de la médiation scolaire")]
    public void ChargeWordingRequiresTheSameRoleAndFullRemit(string claimedRole)
    {
        var nomination = CabinetNomination() with
        {
            ClaimedRole = claimedRole,
            Excerpt = "M. Camille ROBIN, conseiller technique en charge de la médiation, à compter du 8 janvier 2025."
        };

        Assert.False(DatedAppointmentRule.Corroborates(nomination));
    }

    [Fact]
    public void IndirectCabinetRolesRequireExactWordingToIdentifyWhoHoldsTheRemit()
    {
        const string role = "conseillère auprès du directeur chargée de la médiation";
        var nomination = CabinetNomination() with
        {
            ClaimedRole = role,
            Excerpt = $"Mme Camille ROBIN, {role}, à compter du 8 janvier 2025."
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Excerpt = nomination.Excerpt.Replace("chargée de", "chargé de", StringComparison.Ordinal)
        }));
    }

    [Fact]
    public void EquivalentChargeWordingCanEstablishACessationWithinTheClaimedCabinetTenure()
    {
        const string organization = "cabinet du " + CabinetAuthority;
        const string declaredRole = "conseillère technique chargée d’un programme de prévention";
        const string officialRole = "conseillère technique en charge d’un programme de prévention";
        var nomination = CabinetNomination() with
        {
            ClaimedOrganization = organization,
            ClaimedRole = declaredRole + " au sein du " + organization,
            Excerpt = $"Mme Camille ROBIN, {officialRole}, à compter du 8 janvier 2025."
        };
        var cessation = nomination with
        {
            DecisionKind = "fin_fonctions",
            DecisionObservationId = nomination.DecisionObservationId + 1,
            EffectiveOn = new DateOnly(2025, 1, 15),
            Excerpt = $"Il est mis fin aux fonctions de Mme Camille ROBIN en qualité de {officialRole} au {organization}, à compter du 15 janvier 2025."
        };

        var candidate = Assert.Single(NominalIdentityResolution.Evaluate([], [nomination, cessation]).Candidates);
        Assert.Equal(cessation.DecisionObservationId, candidate.ContradictionObservationId);
        Assert.False(DatedAppointmentRule.Contradicts(cessation with
        {
            Excerpt = cessation.Excerpt.Replace("Camille ROBIN", "Camille LENOIR", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with
        {
            Excerpt = cessation.Excerpt.Replace("de la cohésion", "des transports", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with
        {
            Excerpt = cessation.Excerpt.Replace("de prévention", "de concertation", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with
        {
            ClaimedEnd = cessation.EffectiveOn!.Value
        }));
    }

    [Fact]
    public void CorroboratesTheSameUnnamedDelegatedCabinetWithAnOptionalSerialComma()
    {
        const string office = "ministre déléguée auprès de la ministre de l’aménagement, chargée du littoral, des canaux";
        const string signedOffice = office + ", et de la mer";
        var nomination = CabinetNomination() with
        {
            ClaimedRole = CabinetRole,
            ClaimedOrganization = "cabinet de la " + office + " et de la mer",
            Title = "Arrêté du 1er janvier 2025 portant nomination au cabinet de la " + signedOffice,
            ContextExcerpt = $"Sont nommés au cabinet de la {signedOffice} :",
            AuthorityExcerpt = $"La {signedOffice},"
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = "cabinet du " + office + " et de la mer"
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = "cabinet de la " + office + " et des fleuves"
        }));
    }

    [Fact]
    public void CorroboratesAnInflectedElectedOfficialsRemitOnlyWithinTheSameParliamentaryAppointment()
    {
        const string office = "ministre déléguée auprès du ministre de l’intérieur et de la ministre de la transition écologique, chargée des littoraux";
        var nomination = CabinetNomination() with
        {
            ClaimedRole = "conseillère parlementaire et élus",
            ClaimedOrganization = "cabinet de la " + office,
            Title = "Arrêté du 1er janvier 2025 portant nomination au cabinet de la " + office,
            Excerpt = $"Mme Camille ROBIN est nommée conseillère parlementaire et élue au cabinet de la {office}, à compter du 8 janvier 2025.",
            Locator = CabinetArticleLocator + $"segment 1 ({ArticleId})",
            ContextExcerpt = null,
            ContextLocator = null,
            AuthorityExcerpt = $"La {office},"
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { SignatureExcerpt = null }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ClaimedRole = "conseillère parlementaire" }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ClaimedRole = "conseillère politique et élus" }));

        var cessation = nomination with
        {
            DecisionKind = "fin_fonctions",
            EffectiveOn = new DateOnly(2025, 1, 15),
            PublishedOn = new DateOnly(2025, 1, 14),
            Excerpt = $"Il est mis fin aux fonctions de Mme Camille ROBIN en qualité de conseillère parlementaire et élue au cabinet de la {office}, à compter du 15 janvier 2025."
        };
        Assert.True(DatedAppointmentRule.Contradicts(cessation));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with { ClaimedOrganization = "cabinet du ministre des transports" }));
    }

    [Fact]
    public void PreservesAnIndividualAppointmentMatchingAnUnnamedCabinet()
    {
        const string office = "ministre des transports";
        var nomination = CabinetNomination() with
        {
            ClaimedRole = "Conseillère presse",
            ClaimedOrganization = "cabinet du " + office,
            Title = "Arrêté du 1er janvier 2025 portant nomination au cabinet du " + office,
            Excerpt = "Mme Camille ROBIN est nommée conseillère presse au cabinet du " + office + ", à compter du 8 janvier 2025.",
            Locator = CabinetArticleLocator + $"segment 1 ({ArticleId})",
            ContextExcerpt = null,
            ContextLocator = null,
            AuthorityExcerpt = $"Le {office},"
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.True(DatedAppointmentRule.Corroborates(nomination with
        {
            AuthorityExcerpt = null, AuthorityLocator = null, SignatureExcerpt = null, SignatureLocator = null
        }));
    }

    [Fact]
    public void CorroboratesTheCompleteUnnamedCabinetOfAMinisterDelegatedToThePrimeMinister()
    {
        const string office = "ministre délégué auprès de la Première ministre, chargé des relations avec le Parlement";
        var nomination = CabinetNomination() with
        {
            ClaimedRole = "Conseillère parlementaire",
            ClaimedOrganization = $"cabinet du {office}",
            Title = $"Arrêté du 1er janvier 2025 portant nomination au cabinet du {office}",
            ContextExcerpt = $"Sont nommés au cabinet du {office} :",
            AuthorityExcerpt = $"Le {office},",
            Excerpt = "Mme Camille ROBIN, conseillère parlementaire, à compter du 8 janvier 2025 ;"
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ClaimedOrganization = "cabinet ministériel" }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = "cabinet du ministre délégué chargé des relations avec le Parlement"
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = nomination.ClaimedOrganization.Replace("Première ministre", "ministre de la cohésion", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ClaimedRole = "Conseillère politique" }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { SignatureLocator = null }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ContextLocator = nomination.ContextLocator!.Replace("/global/", "/other/", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = $"cabinet de Monsieur Julien Perrin, alors {office}"
        }));

        var individual = nomination with
        {
            Excerpt = $"Mme Camille ROBIN est nommée conseillère parlementaire au cabinet du {office}, à compter du 8 janvier 2025.",
            ContextExcerpt = null,
            ContextLocator = null
        };
        Assert.True(DatedAppointmentRule.Corroborates(individual));
        Assert.False(DatedAppointmentRule.Corroborates(individual with
        {
            AuthorityExcerpt = null, AuthorityLocator = null, SignatureExcerpt = null, SignatureLocator = null
        }));
    }

    [Fact]
    public void CorroboratesADatedRoleInThePrimeMinistersCabinetComposition()
    {
        var nomination = CabinetNomination() with
        {
            ClaimedRole = "Conseillère presse",
            ClaimedOrganization = "cabinet de Monsieur Jules Perrin, alors Premier ministre",
            Title = "Arrêté du 1er janvier 2025 relatif à la composition du cabinet du Premier ministre",
            ContextExcerpt = "Sont nommés au cabinet du Premier ministre :",
            AuthorityExcerpt = "Le Premier ministre,",
            Excerpt = "Conseillère presse : Mme Camille ROBIN, à compter du 8 janvier 2025."
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Excerpt = "Conseillère presse : Mme Camille ROBIN."
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = "cabinet de Monsieur Julien Perrin, alors Premier ministre"
        }));
    }

    [Fact]
    public void RequiresOneDirectMinisterAndTheEntirePortfolioInTheNamedClaim()
    {
        const string office = "ministre des territoires, du logement et de la nature";
        var nomination = CabinetNomination() with
        {
            ClaimedRole = CabinetRole,
            ClaimedOrganization = $"cabinet de Monsieur Jules Perrin, alors {office}",
            Title = $"Arrêté du 1er janvier 2025 portant nomination au cabinet du {office}",
            ContextExcerpt = $"Sont nommés au cabinet du {office} :",
            AuthorityExcerpt = $"Le {office},"
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { AuthorityExcerpt = $"La {office}," }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedOrganization = "cabinet de Monsieur Jules Perrin, alors ministre des territoires"
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            SignatureExcerpt = "Fait le 1er janvier 2025.\nPour le ministre et par délégation :\nJules Perrin"
        }));
        Assert.Null(JorfConnector.ReadCabinetSignatory($"Le {office} et ministre des transports,", nomination.SignatureExcerpt!));
    }

    [Fact]
    public void RequiresCollectiveAppointmentExcerptsFromTheSameArticleAndTextVersion()
    {
        var nomination = CabinetNomination();

        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ContextLocator = nomination.ContextLocator!.Replace("/global/", "/other/", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ContextLocator = nomination.ContextLocator!.Replace("segment 1", "segment 4", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            AuthorityLocator = nomination.AuthorityLocator!.Replace("segment 1", "segment 2", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            SignatureLocator = nomination.SignatureLocator!.Replace("/global/", "/other/", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            AuthorityLocator = "20250102-120000/" + nomination.AuthorityLocator,
            SignatureLocator = "20250102-120000/" + nomination.SignatureLocator
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { TextId = "JORFTEXT000000000002" }));
    }

    [Fact]
    public void RequiresTheSignatureDateAndExplicitCollectiveEffectiveDate()
    {
        var nomination = CabinetNomination();

        Assert.False(DatedAppointmentRule.Corroborates(nomination with { SignedOn = nomination.SignedOn!.Value.AddDays(-1) }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Title = nomination.Title.Replace("de la cohésion", "des transports", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { EffectiveOn = null }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Excerpt = nomination.Excerpt.Replace(", à compter du 8 janvier 2025", "", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            ClaimedStart = nomination.ClaimedStart.AddDays(1), EffectiveOn = nomination.ClaimedStart.AddDays(1)
        }));
    }

    [Fact]
    public void CorroboratesTheFullAdministrativeTitleAndMinistryFromTheOpinion()
    {
        var nomination = OpinionOffice(
            "chargée de mission au sein du ministère de l'intérieur", "ministère de l'intérieur",
            "administrative_assignment") with
        {
            Excerpt = "Mme Camille Robin est nommée chargée de mission au sein du ministère de l’intérieur, à compter du 8 janvier 2025."
        };

        Assert.True(DatedAppointmentRule.Corroborates(nomination));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with { ClaimedOrganization = "ministère des armées" }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Excerpt = nomination.Excerpt.Replace("de l’intérieur", "des armées", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Corroborates(nomination with
        {
            Excerpt = "Mme Camille Robin est nommée chargée de mission, précédemment au sein du ministère de l’intérieur, à compter du 8 janvier 2025."
        }));
    }

    [Fact]
    public void ChecksTheNameDelegationAndExplicitDateInTheSameCessation()
    {
        var cessation = GovernmentNomination() with
        {
            DecisionKind = "fin_fonctions",
            Excerpt = "Il est mis fin aux fonctions de Mme Camille Robin en qualité de haute-commissaire à la prévention des inondations, déléguée auprès de la ministre de la transition écologique, à compter du 15 décembre 2020.",
            EffectiveOn = new DateOnly(2020, 12, 15),
            PublishedOn = new DateOnly(2020, 12, 14),
            GovernmentActSilent = false
        };

        Assert.True(DatedAppointmentRule.Contradicts(cessation));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with
        {
            Excerpt = cessation.Excerpt.Replace("Camille Robin", "Camille Perrin", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with
        {
            Excerpt = cessation.Excerpt.Replace("de la transition écologique", "des armées", StringComparison.Ordinal)
        }));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with
        {
            Excerpt = cessation.Excerpt.Replace(", à compter", ". Mme Louise Perrin est nommée à compter", StringComparison.Ordinal)
        }));
    }

    [Fact]
    public void ContradictsOnlyAnExplicitCessationDuringTheClaimedTenure()
    {
        var cessation = InstitutionalNomination() with
        {
            DecisionKind = "fin_fonctions",
            Excerpt = "Il est mis fin aux fonctions de Mme Camille Robin en qualité de directrice générale des études, à compter du 15 janvier 2025.",
            EffectiveOn = new DateOnly(2025, 1, 15),
            PublishedOn = new DateOnly(2025, 1, 14)
        };

        Assert.True(DatedAppointmentRule.Contradicts(cessation));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with { ClaimedEnd = cessation.EffectiveOn!.Value }));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with { ClaimedStart = cessation.EffectiveOn!.Value.AddDays(1) }));
        Assert.False(DatedAppointmentRule.Contradicts(cessation with
        {
            Excerpt = "Il est mis fin aux fonctions de Mme Camille Robin en qualité de directrice générale des études."
        }));
    }

    private static DatedAppointmentCandidate GovernmentNomination() => new(
        Guid.Empty, Guid.Empty, 1, 2, "Camille Robin", "Camille ROBIN",
        "Haute-commissaire à la prévention des inondations, déléguée auprès de la ministre de la transition écologique",
        "ministre de la transition écologique", "administrative_assignment", Signature, new DateOnly(2021, 1, 1),
        new DateOnly(2022, 1, 1), "nomination", ArticleId,
        "Décret du 3 septembre 2019 relatif à la composition du Gouvernement",
        "Mme Camille ROBIN, haute-commissaire à la prévention des inondations. " + Delegation,
        ArticleLocator + $"segments 2–3 ({ArticleId})", Heading, ArticleLocator + $"segment 1 ({ArticleId})",
        Signature.AddDays(1), Signature, null, true);

    private static DatedAppointmentCandidate InstitutionalNomination() => new(
        Guid.Empty, Guid.Empty, 1, 2, "Camille ROBIN", "Camille Robin", "Directrice générale",
        "Direction générale des études", "administrative_assignment", new DateOnly(2025, 1, 8), new DateOnly(2025, 1, 16),
        new DateOnly(2025, 1, 20), "nomination", ArticleId, "Décret du 1er janvier 2025 portant nomination",
        "Mme Camille Robin est nommée directrice générale des études, à compter du 8 janvier 2025.",
        ArticleLocator + $"segment 1 ({ArticleId})", null, null, new DateOnly(2025, 1, 2), new DateOnly(2025, 1, 1),
        new DateOnly(2025, 1, 8), false);

    private static DatedAppointmentCandidate OpinionOffice(string title, string organization, string kind)
    {
        const string documentKey = HatvpMobilityOpinionObservations.Source + ":ethics:2025-A-203";
        var evidence = new ObservationEvidence(documentKey + ":office", "Page 1, paragraphe 1, phrase 1",
            "official_record", new(2025, 1, 20), []);
        var employer = new OrganizationObservation(evidence with { ExternalId = documentKey + ":organization" },
            documentKey + ":organization", organization, "documented_organization", "public", null, [], []);
        var office = new PositionObservation(evidence, documentKey + ":subject", employer.SourceEntityId, title, kind,
            "ended", new(2025, 1, 8), new(2025, 1, 16));

        return InstitutionalNomination() with
        {
            ClaimedRole = office.Title,
            ClaimedOrganization = employer.DisplayName,
            PositionKind = office.PositionKind,
            ClaimedStart = office.EffectiveFrom!.Value,
            ClaimedEnd = office.EffectiveTo!.Value,
            ObservedOn = office.Evidence.ObservedOn!.Value
        };
    }

    private static DatedAppointmentCandidate CabinetNomination() => OpinionOffice(
        "conseillère affaires européennes et prévention des inondations au sein du cabinet de Monsieur Jules Perrin, " +
        "alors ministre délégué chargé de l'aménagement",
        "cabinet de Monsieur Jules Perrin, alors ministre délégué chargé de l'aménagement", "ministerial_cabinet") with
        {
            Title = "Arrêté du 1er janvier 2025 portant nomination au cabinet du " + CabinetAuthority,
            Excerpt = "Mme Camille ROBIN, conseillère affaires européennes et prévention des inondations, à compter du 8 janvier 2025.",
            Locator = CabinetArticleLocator + $"segment 3 ({ArticleId})",
            ContextExcerpt = $"Sont nommés au cabinet du {CabinetAuthority} :",
            ContextLocator = CabinetArticleLocator + $"segment 1 ({ArticleId})",
            TextId = CabinetTextId,
            AuthorityExcerpt = $"Le {CabinetAuthority},",
            AuthorityLocator = $"{CabinetVersionPath} :: /TEXTE_VERSION/VISAS/CONTENU, segment 1 ({CabinetTextId})",
            SignatureExcerpt = "Fait le 1er janvier 2025.\nJules Perrin",
            SignatureLocator = $"{CabinetVersionPath} :: /TEXTE_VERSION/SIGNATAIRES/CONTENU, segments 1–2 ({CabinetTextId})"
        };
}
