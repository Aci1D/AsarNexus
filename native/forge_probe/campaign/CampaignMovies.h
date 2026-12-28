#pragma once
#include "CampaignMovieApi.h"
#include "NativePatchSet.h"
#include <string>
#include <vector>
namespace asar {
struct MovieInput {std::string path;movie::Metadata metadata;};
DWORD PrepareCampaignMovies(unsigned char* image,const std::vector<MovieInput>& inputs,NativePatchSet& patches);
std::string CampaignMoviesEvidence();
}
