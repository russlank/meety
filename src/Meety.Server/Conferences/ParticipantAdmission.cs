using Meety.Server.Diagnostics;
using Meety.Server.Hosting;
using Meety.Server.Media;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Meety.Server.Conferences;

/// <summary>One person who may enter a running meeting. The caller has decided that: Meety's page for
/// its visitor, an application with an integration key for its participant. <c>MayBeInside</c>: the id
/// is the participant's own for the whole meeting, so an earlier connection may still be there.</summary>
internal sealed record Entrant(string Room, MeetingKind Kind, string ParticipantId, string DisplayName, bool MayBeInside);

/// <summary>The last step of entering a meeting, the same for Meety's page and for other applications:
/// is there a place, and the token with which LiveKit lets the person in. Nobody is connected yet, and
/// nothing is stored.</summary>
internal sealed class ParticipantAdmission(
    ILiveKitRooms rooms, LiveKitAccessTokens tokens, MeetyMetrics metrics, SessionCorrelation correlation, ILogger<ParticipantAdmission> logger)
{
    /// <summary>The access token, or the answer when the meeting is full. Throws
    /// <see cref="LiveKitUnavailableException"/> when LiveKit cannot be asked.</summary>
    public async Task<(string? AccessToken, ProblemHttpResult? Problem)> AdmitAsync(
        HttpContext context, Entrant entrant, RoomOccupancy occupancy, CancellationToken cancellationToken)
    {
        string kind = RequestOutcome.MeetingKindName(entrant.Kind);
        logger.JoinOccupancy(kind, occupancy.Participants, occupancy.MaxParticipants);

        // LiveKit enforces the limit at connect time but tells the client only that the connection
        // failed; checking here gives a clear answer (simultaneous joins still race). Somebody who is
        // inside takes no further place: the new connection replaces the earlier one.
        if (occupancy.IsFull
            && !(entrant.MayBeInside && await rooms.HasParticipantAsync(entrant.Room, entrant.ParticipantId, cancellationToken).ConfigureAwait(false)))
        {
            return (null, ConferenceProblems.Full());
        }

        string token = tokens.CreateJoinToken(entrant.Room, entrant.ParticipantId, entrant.DisplayName);
        logger.JoinTokenIssued();
        metrics.Joined(entrant.Kind);

        // Diagnostic profile: the browser's reports and LiveKit's events for this participant join this trace.
        correlation.RememberParticipant(entrant.ParticipantId, context.Features.Get<IHttpActivityFeature>()?.Activity);
        return (token, null);
    }
}
